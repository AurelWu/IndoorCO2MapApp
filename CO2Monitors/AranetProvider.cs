using IndoorCO2MapAppV2.Bluetooth;
using IndoorCO2MapAppV2.DebugTools;
using IndoorCO2MapAppV2.Enumerations;
using Plugin.BLE.Abstractions;
using Plugin.BLE.Abstractions.Contracts;
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.ConstrainedExecution;
using System.Threading;
using System.Threading.Tasks;

namespace IndoorCO2MapAppV2.CO2Monitors
{
    internal class AranetProvider : BaseCO2MonitorProvider
    {
        // UUIDs
        private static readonly Guid SERVICE_UUID = Guid.Parse("0000FCE0-0000-1000-8000-00805f9b34fb");
        private static readonly Guid OLD_VERSION_SERVICE_UUID = Guid.Parse("f0cd1400-95da-4f4b-9ac8-aa55d312af0c");

        private static readonly Guid LIVE_CHARACTERISTICS_UUID = Guid.Parse("f0cd3001-95da-4f4b-9ac8-aa55d312af0c");
        private static readonly Guid TOTAL_READINGS_CHARACTERISTIC_UUID = Guid.Parse("f0cd2001-95da-4f4b-9ac8-aa55d312af0c");
        private static readonly Guid WRITE_CHARACTERISTIC_UUID = Guid.Parse("f0cd1402-95da-4f4b-9ac8-aa55d312af0c");
        private static readonly Guid HISTORY_V2_CHARACTERISTIC_UUID = Guid.Parse("f0cd2005-95da-4f4b-9ac8-aa55d312af0c");

        private IService? _service;
        private ICharacteristic? _liveCharacteristic;
        private ICharacteristic? _totalDataPointsCharacteristic;
        private ICharacteristic? _writerCharacteristic;
        private ICharacteristic? _historyV2Characteristic;

        private static bool IsOldVersion { get; set; }

        //private static string SensorVersion { get; set; } = ""; //we might not need this at all the way we do it now
                
        /// <summary>
        /// Fully initialize the Aranet sensor:
        /// 1. Find correct service
        /// 2. Discover characteristics
        /// </summary>
        public override async Task<bool> InitializeAsync(IDevice device)
        {
            ActiveDevice = device;
            

            //CO2MonitorManager.Instance.ActiveCO2MonitorProvider = this;
            //if (IsGattValid() == true && errorReadingHappened == false) for Aranet we always just reinitialize as connections get closed aggressively
            // Find new-version service, fall back to old
            _service =
                await TryGetServiceAsync(device, SERVICE_UUID) ??
                await TryGetServiceAsync(device, OLD_VERSION_SERVICE_UUID);

            if (_service == null)
            {
                Debug.WriteLine("Aranet service not found.");
                return false;
            }

            IsOldVersion = _service.Id == OLD_VERSION_SERVICE_UUID;

            return await DiscoverCharacteristicsAsync(_service);
        }

        protected override bool IsGattValid()
        {
            return
                _service != null &&
                _liveCharacteristic != null &&
                _totalDataPointsCharacteristic != null &&
                _writerCharacteristic != null &&
                _historyV2Characteristic != null;
        }

        // Drop the cached GATT handles; the base class disconnects afterwards. Keeping
        // stale handles across a reconnect is what caused silent read failures.
        protected override Task OnTearDownAsync()
        {
            _service = null;
            _liveCharacteristic = null;
            _totalDataPointsCharacteristic = null;
            _writerCharacteristic = null;
            _historyV2Characteristic = null;
            Logger.WriteToLog("Aranet disposed", LogMode.Verbose);
            return Task.CompletedTask;
        }

        /// <summary>
        /// Discover all required characteristics in provided service.
        /// </summary>
        private async Task<bool> DiscoverCharacteristicsAsync(IService service)
        {
            _liveCharacteristic =
                await TryGetCharacteristicAsync(service, LIVE_CHARACTERISTICS_UUID);
            _totalDataPointsCharacteristic =
                await TryGetCharacteristicAsync(service, TOTAL_READINGS_CHARACTERISTIC_UUID);
            _writerCharacteristic =
                await TryGetCharacteristicAsync(service, WRITE_CHARACTERISTIC_UUID);
            _historyV2Characteristic =
                await TryGetCharacteristicAsync(service, HISTORY_V2_CHARACTERISTIC_UUID);

            bool ok =
                _liveCharacteristic != null &&
                _totalDataPointsCharacteristic != null &&
                _writerCharacteristic != null &&
                _historyV2Characteristic != null;

            if (!ok)
                Debug.WriteLine("Initialization incomplete: missing one or more characteristics.");
            Debug.WriteLine("Initialization complete: all characteristics found");
            return ok;
        }

        /// <summary>
        /// True when the sensor returned GATT error 2 (READ_NOT_PERMITTED),
        /// which means Smart Home Integration is disabled in the Aranet app.
        /// </summary>
        public bool IsSmartHomeDisabled { get; private set; }

        /// <summary>
        /// Read current CO2 from live characteristic.
        /// </summary>
        protected override async Task<int> DoReadCurrentCO2Async()
        {

            if (_liveCharacteristic == null || !_liveCharacteristic.CanRead)
                return 0;

            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var result = await _liveCharacteristic.ReadAsync(cts.Token);

                // GATT status 2 = READ_NOT_PERMITTED → Smart Home Integration is disabled
                if (result.resultCode == 2)
                {
                    IsSmartHomeDisabled = true;
                    Logger.WriteToLog("AranetProvider|DoReadCurrentCO2Async: GATT READ_NOT_PERMITTED (2) — Smart Home Integration disabled");
                    return 0;
                }

                IsSmartHomeDisabled = false;
                var data = result.data;

                return data.Length >= 2
                    ? (data[1] << 8) | data[0]
                    : 0;
            }
            catch (Exception ex)
            {
                Logger.WriteToLog("DoReadCurrentCO2Async failed: " + ex.Message, LogMode.Verbose);
                return 0;
            }
        }

        protected override async Task<int> DoReadUpdateIntervalAsync()
        {
            if (_liveCharacteristic == null || !_liveCharacteristic.CanRead)
                return 0;

            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var result = await _liveCharacteristic.ReadAsync(cts.Token);

                if (result.resultCode == 2)
                    return 0;

                var data = result.data;
                return data.Length >= 11
                    ? (data[10] << 8) | data[9]
                    : 0;
            }
            catch (Exception ex)
            {
                Logger.WriteToLog("DoReadUpdateIntervalAsync failed: " + ex.Message, LogMode.Verbose);
                return 0;
            }
        }


        /// <summary>
        /// Read total number of stored datapoints (if available).
        /// </summary>
        public async Task<int?> ReadTotalDataPointsAsync()
        {
            if (!await EnsureConnectionIsValidAsync())
                return null;

            if (_totalDataPointsCharacteristic == null || !_totalDataPointsCharacteristic.CanRead)
                return null;

            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var result = await _totalDataPointsCharacteristic.ReadAsync(cts.Token);
                var data = result.data;

                return data.Length >= 2
                    ? (data[1] << 8) | data[0]
                    : null;
            }
            catch (Exception ex)
            {
                Logger.WriteToLog("ReadTotalDataPointsAsync failed: " + ex.Message, LogMode.Verbose);
                return null;
            }
        }

        /// <summary>
        /// Interval and age of the newest reading, from the live characteristic (f0cd3001):
        /// co2, temperature, pressure, humidity, battery, status, interval (bytes 9–10),
        /// seconds since the last reading (bytes 11–12). Null if unavailable.
        /// </summary>
        private async Task<(int IntervalSec, int AgoSec, long ReadAtMs)?> ReadTimingAsync()
        {
            if (_liveCharacteristic == null || !_liveCharacteristic.CanRead)
                return null;

            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                long requestedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var result = await _liveCharacteristic.ReadAsync(cts.Token);
                // The sensor answered somewhere during the read; the midpoint halves the error
                // a slow Bluetooth round trip adds to the estimated time of the newest reading.
                long readAtMs = (requestedAtMs + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) / 2;
                var data = result.data;
                if (result.resultCode == 2 || data == null || data.Length < 13)
                    return null;

                int interval = (data[10] << 8) | data[9];
                int ago = (data[12] << 8) | data[11];
                return interval > 0 ? (interval, ago, readAtMs) : null;
            }
            catch (Exception ex)
            {
                Logger.WriteToLog("AranetProvider|ReadTimingAsync failed: " + ex.Message, LogMode.Verbose);
                return null;
            }
        }

        // The first reading counted for the current recording start. Whether a reading taken
        // within a second or so of the start belongs to the recording can't be told reliably
        // ("ago" has whole-second resolution, plus Bluetooth latency), and no rounding rule
        // fixes that: any fixed threshold on a wobbling estimate flips. So it is decided once
        // and remembered; later reads count whole intervals from that reading, which tolerates
        // ±half an interval of error. Persisted, so a reconnect (new provider instance) or an
        // app restart with recording recovery reuses the decision instead of making it again.
        private const string AnchorPreferenceKey = "AranetHistoryAnchor";
        private long _anchorSinceMs = -1;
        private long _anchorFirstReadingMs;

        private bool TryLoadAnchor(long sinceMs)
        {
            if (_anchorSinceMs == sinceMs) return true;

            var parts = Preferences.Get(AnchorPreferenceKey, "").Split('|');
            if (parts.Length == 3
                && long.TryParse(parts[0], out long since) && since == sinceMs
                && parts[1] == ActiveDevice?.Id.ToString()
                && long.TryParse(parts[2], out long firstReadingMs))
            {
                _anchorSinceMs = since;
                _anchorFirstReadingMs = firstReadingMs;
                return true;
            }
            return false;
        }

        private void SaveAnchor(long sinceMs, long firstReadingMs)
        {
            _anchorSinceMs = sinceMs;
            _anchorFirstReadingMs = firstReadingMs;
            Preferences.Set(AnchorPreferenceKey, $"{sinceMs}|{ActiveDevice?.Id}|{firstReadingMs}");
        }

        /// <summary>
        /// How many of the newest readings were taken at or after <paramref name="sinceMs"/>,
        /// together with the total it refers to. Null if the timing can't be read — the caller
        /// then falls back to "the last N minutes".
        /// </summary>
        private async Task<(int Count, int Total)?> CountReadingsSinceAsync(long sinceMs)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var before = await ReadTimingAsync();
                if (before == null) return null;
                int? total = await ReadTotalDataPointsAsync();
                if (total == null) return null;
                var after = await ReadTimingAsync();
                if (after == null) return null;

                // "Seconds since last reading" went down: the sensor stored a reading between
                // the two timing reads, so the total may belong to either. Read again.
                if (after.Value.AgoSec < before.Value.AgoSec) continue;

                long intervalMs = after.Value.IntervalSec * 1000L;
                long newestMs = after.Value.ReadAtMs - after.Value.AgoSec * 1000L;
                if (total.Value == 0 || newestMs < sinceMs)
                    return (0, total.Value);

                int count;
                if (TryLoadAnchor(sinceMs))
                {
                    count = (int)Math.Round((double)(newestMs - _anchorFirstReadingMs) / intervalMs) + 1;
                }
                else
                {
                    count = (int)((newestMs - sinceMs) / intervalMs) + 1;
                    SaveAnchor(sinceMs, newestMs - (count - 1) * intervalMs);
                }
                count = Math.Clamp(count, 0, total.Value);

                Logger.WriteToLog($"AranetProvider|since start: ago={after.Value.AgoSec}s interval={after.Value.IntervalSec}s total={total} count={count}", LogMode.Verbose);
                return (count, total.Value);
            }
            return null;
        }

        /// <summary>
        /// Read CO2 history block from sensor. Returns null if anything goes wrong, returns empty array if the sensor returned data but data length is less than 10
        /// </summary>
        protected override async Task<ushort[]?> DoReadHistoryAsync(ushort amountOfMinutes, int sensorUpdateInterval, long? sinceUnixMs)
        {
            if (!await EnsureConnectionIsValidAsync())
                return null;

            if (_writerCharacteristic == null ||
                _historyV2Characteristic == null ||
                !_writerCharacteristic.CanWrite ||
                !_historyV2Characteristic.CanRead)
            {
                return null;
            }

            try
            {
                // 1. How many of the newest points to read, and the total they count back from.
                //    Preferably the readings taken since the recording start: "the last N
                //    minutes" slides whenever the sensor stores a reading, so its first point
                //    dropped out and came back every minute.
                int totalDataPoints;
                int pointsToRead;
                var sinceStart = sinceUnixMs is long since ? await CountReadingsSinceAsync(since) : null;
                if (sinceStart != null)
                {
                    (pointsToRead, totalDataPoints) = sinceStart.Value;
                    if (pointsToRead == 0)
                        return [];
                }
                else
                {
                    int? total = await ReadTotalDataPointsAsync();
                    if (total == null || total == 0)
                        return [];
                    totalDataPoints = total.Value;

                    int elapsedIntervals = amountOfMinutes;
                    if (sensorUpdateInterval == 120)
                        elapsedIntervals /= 2;
                    else if (sensorUpdateInterval == 300)
                        elapsedIntervals /= 5;
                    else if (sensorUpdateInterval == 600)
                        elapsedIntervals /= 10;
                    pointsToRead = elapsedIntervals;
                }

                // 2. Start index of the last N points. Aranet numbers its history from 1, so
                //    they are total-N+1 .. total.
                int startIndex = totalDataPoints - pointsToRead + 1;
                if (startIndex < 1)
                    startIndex = 1;

                Debug.WriteLine($"TotalDataPoints: {totalDataPoints}, StartIndex: {startIndex}, PointsToRead: {pointsToRead}");

                if (_writerCharacteristic.WriteType != Plugin.BLE.Abstractions.CharacteristicWriteType.Default)
                    _writerCharacteristic.WriteType = Plugin.BLE.Abstractions.CharacteristicWriteType.Default;

                // Paginated read — Aranet returns one BLE-MTU page per request;
                // keep requesting from the advancing index until all points are fetched.
                var allValues = new List<ushort>();
                int currentIndex = startIndex;
                int remaining = pointsToRead;

                while (remaining > 0)
                {
                    byte[] packet = CreateCO2HistoryRequestPacket((ushort)currentIndex);

                    try
                    {
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                        await _writerCharacteristic.WriteAsync(packet, cts.Token);
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"WriteAsync failed: {ex.Message}");
                        break;
                    }

                    await Task.Delay(35);

                    using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    var pageResult = await _historyV2Characteristic.ReadAsync(readCts.Token);
                    var data = pageResult.data;

                    if (data.Length < 10) break;

                    byte count = data[9];
                    if (count == 0) break;

                    for (int i = 0; i < count; i++)
                        allValues.Add(BitConverter.ToUInt16(data, 10 + i * 2));

                    currentIndex += count;
                    remaining   -= count;
                }

                return allValues.Count > 0 ? allValues.ToArray() : [];
            }
            catch (Exception ex)
            {
                Logger.WriteToLog("DoReadHistoryAsync failed: " + ex.Message, LogMode.Verbose);
                return null;
            }
        }


        /// <summary>
        /// Create CO2 history request packet.
        /// </summary>
        public static byte[] CreateCO2HistoryRequestPacket(ushort start)
        {
            using var memoryStream = new MemoryStream();
            byte header = 0x61;
            byte co2ID = 0x04;
            using (var binaryWriter = new BinaryWriter(memoryStream))
            {
                binaryWriter.Write(header);       // Write 1 byte
                binaryWriter.Write(co2ID);   // Write 1 byte
                binaryWriter.Write(start);        // Write 2 bytes (little-endian by default) //
            }

            byte[] data = memoryStream.ToArray();

            //System.Diagnostics.Debug.WriteLine("Sent data: " + BitConverter.ToString(data));
            return memoryStream.ToArray();
        }
    }
}
