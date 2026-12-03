using CommunityToolkit.Mvvm.ComponentModel;
using IndoorCO2MapAppV2.CO2Monitors;
using IndoorCO2MapAppV2.DebugTools;
using IndoorCO2MapAppV2.Enumerations;
using IndoorCO2MapAppV2.Resources.Strings;
using IndoorCO2MapAppV2.Spatial;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace IndoorCO2MapAppV2.Recording
{
    public sealed partial class RecordingManager : ObservableObject
    {
        private static readonly Lazy<RecordingManager> _instance =
            new(() => new RecordingManager());
        public static RecordingManager Instance => _instance.Value;

        private readonly CO2MonitorManager _monitor = CO2MonitorManager.Instance;
        private PeriodicTimer? _timer;
        private CancellationTokenSource? _cts;

        [ObservableProperty]
        private BuildingRecording? activeRecording;

        public bool IsRecording => ActiveRecording != null;

        public event Action? MeasurementDataUpdated;

        public static RecordingRecoverySnapshot CurrentSnapShot { get; set; } = new RecordingRecoverySnapshot();

        public bool NeedsTrimRestore { get; set; } = false;

        private volatile int _snapshotGeneration = 0;

        private const int MaxHistoryMinutes = 480;

        bool inkBirdRecoveryDone = false;

        private RecordingManager() { }

        // ----------------------------------------------------------------------
        // START RECORDING
        // ----------------------------------------------------------------------
        public async Task StartRecordingAsync(string nwrType, long nwrID, double latitude, double longitude, string locationName, string monitorType, string deviceID, bool prerecording)
        {
            if (IsRecording)

            {
                Logger.WriteToLog("Already recording, overwriting current one with fresh one.");
            }

            long startTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            

            if(prerecording)
            {
                startTime -= 15 * 60 * 1000; // 15 minutes hardcoded is okay here, we dont really want to change that
            }
            else
            {
                startTime -= 2 * 60 * 1000; // grab last 2 sensor readings immediately
            }

            var rec = new BuildingRecording
            {
                NwrId = nwrID,
                NwrType = nwrType,
                LocationName = locationName,
                Latitude = latitude,
                Longitude = longitude,
                RecordingStart = startTime,
                MeasurementData = new(),
                CO2MonitorType = monitorType,
                DoorWindowState = TriState.Unknown,
                VentilationState = TriState.Unknown,
                CustomNotes = "",
                AdditionalDataByParameter = new(),
                MonitorID = deviceID,
            };


            _snapshotGeneration++;
            NeedsTrimRestore = false;
            inkBirdRecoveryDone = false;
            // The history buffer is shared across recordings and survives a stop, so a
            // fresh recording must start from nothing — otherwise a failed first read
            // leaves the previous recording's curve in place for this one to adopt.
            _monitor.ClearHistory();
            ActiveRecording = rec;
            SaveRecoverySnapshot(rec, deviceID);
            _cts?.Cancel();
            _cts?.Dispose();
            _timer?.Dispose();
            _cts = new CancellationTokenSource();
            _timer = new PeriodicTimer(TimeSpan.FromSeconds(30)); //updates every 30 seconds.

            // Re-read the interval for every recording: it is otherwise only read when
            // the sensor is selected, so changing it on the device mid-session left us
            // spacing samples by the stale value. Awaited so the first history read
            // below already uses the fresh one. Keeps the old value if the read fails.
            await _monitor.RefreshUpdateIntervalAsync();

            _ = RunLoopAsync(_cts.Token);
#if ANDROID
            await EnsureNotificationPermissionAsync();
            StartRecordingService();
#endif
        }

        // ----------------------------------------------------------------------
        // STOP RECORDING
        // ----------------------------------------------------------------------
        public async Task StopRecordingAsync()
        {
            Logger.WriteToLog("StopRecordingAsync called", LogMode.Verbose);
            if (!IsRecording)
                return;

            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
            _timer?.Dispose();
            _timer = null;

            _snapshotGeneration++;
            _snapshotWriteCts?.Cancel();
            NeedsTrimRestore = false;
            ActiveRecording = null;
            Preferences.Remove("RecordingState");
            CurrentSnapShot = new RecordingRecoverySnapshot();
#if ANDROID
            StopRecordingService();
#endif
        }

        public Task TriggerImmediateUpdateAsync()
        {
            if (!IsRecording) return Task.CompletedTask;
            return ReadAndStoreLatestAsync();
        }

        // ----------------------------------------------------------------------
        // MAIN LOOP
        // ----------------------------------------------------------------------
        private async Task RunLoopAsync(CancellationToken token)
        {
            Logger.WriteToLog("RunLoopAsync called", LogMode.Verbose);
            try
            {
                // Immediate first read — don't wait for the first 30-second tick
                await ReadAndStoreLatestAsync();

                while (await _timer!.WaitForNextTickAsync(token))
                {
                    Logger.WriteToLog("RunLoopAsync|in while loop before ReadAndStoreLatestAsync", LogMode.Verbose);
                    await ReadAndStoreLatestAsync();
                    Logger.WriteToLog("RunLoopAsync|in while loop after ReadAndStoreLatestAsync", LogMode.Verbose);
                }
            }
            catch (OperationCanceledException)
            {
                Logger.WriteToLog("OperationCanceledException caught in RunLoopAsync", LogMode.Verbose);
            }
        }

        // ----------------------------------------------------------------------
        // READ HISTORY & STORE POINTS
        // ----------------------------------------------------------------------
        private async Task ReadAndStoreLatestAsync()
        {
            Logger.WriteToLog("ReadAndStoreLatestAsync() called", LogMode.Verbose);
            var recording = ActiveRecording;
            if (recording == null)
                return;

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long minutes = (now - recording.RecordingStart) / 60000;

            if (minutes < 1)
                return;

            await EnsureSensorConnectedAsync(recording);

            // On failure Co2History keeps its previous contents, which may belong to an
            // earlier recording. Skipping the tick leaves the data collected so far
            // untouched; rebuilding from a stale buffer is what made the chart freeze.
            // Readings since the start, not "the last N minutes": the last N slides whenever
            // the sensor stores a reading, so the first point dropped out and came back every
            // minute and the chart jumped. The 8-hour cap on what is read over Bluetooth stays.
            long since = Math.Max(recording.RecordingStart, now - MaxHistoryMinutes * 60_000L);
            if (!await _monitor.RefreshHistoryAsync((ushort)Math.Min(minutes, MaxHistoryMinutes), since))
            {
                Logger.WriteToLog("ReadAndStoreLatestAsync| history read failed - keeping last good data");
                return;
            }

            // Re-check after the await. Identity, not just null: a read started under a
            // previous recording can land here after a new one began, and would then
            // overwrite the new recording's data and recovery snapshot with old values.
            if (!ReferenceEquals(recording, ActiveRecording))
            {
                Logger.WriteToLog("ReadAndStoreLatestAsync| recording changed during read - discarding result", LogMode.Verbose);
                return;
            }

            var hist = _monitor.Co2History;
            if (hist == null || hist.Count == 0)
                return;

            if (recording.MeasurementData != null)
            {
                //=> needs to handle Inkbird Recovery setup
                if(recording.CO2MonitorType == CO2MonitorType.InkbirdIAMT1.ToString() && !inkBirdRecoveryDone)
                {
                    // Guarded: the provider may have been swapped or torn down while this
                    // read was in flight, and the dereference below used to throw inside
                    // the recording loop.
                    if (_monitor.ActiveCO2MonitorProvider is InkbirdProvider m)
                    {
                        var recData = recording.MeasurementData;
                        m.assembledCO2History = new List<ushort>();
                        foreach(var r in recData)
                        {
                            m.assembledCO2History.Add(r.Ppm);
                        }
                        inkBirdRecoveryDone = true;
                        hist = m.assembledCO2History;
                    }
                }
                recording.MeasurementData.Clear();
                Logger.WriteToLog("ReadAndStoreLatestAsync| clearing MeasurementData", LogMode.Verbose);
            }

            int interval = 1;
            if(CO2MonitorManager.Instance.UpdateInterval == 120)
            {
                interval = 2;
            }
            else if(CO2MonitorManager.Instance.UpdateInterval == 180)
            {
                interval = 3;
            }
            else if(CO2MonitorManager.Instance.UpdateInterval == 300)
            {
                interval = 5;
            }
            else if(CO2MonitorManager.Instance.UpdateInterval == 600)
            {
                interval = 10;
            }
            int offset = 0;

            foreach (var v in hist)
            {
                recording.MeasurementData.Add(new CO2Reading(v, offset, DateTime.Now));
                offset += interval;
            }
            Logger.WriteToLog("ReadAndStoreLatestAsync |Before MeasurementDataUpdated?.Invoke()", LogMode.Verbose);
            SaveRecoverySnapshot(recording, recording.MonitorID);
            MeasurementDataUpdated?.Invoke();
#if ANDROID
            RecordingNotification.Update();
#endif
        }

        /// <summary>
        /// Reconnects the recording's sensor when there is no connection at all — e.g. the
        /// reconnect after returning to the foreground failed with GATT 133. Nothing else
        /// retries while a recording runs: the provider's own reconnect
        /// (EnsureConnectionIsValidAsync) needs a provider to exist, and the main page's
        /// reconnect timer only runs while that page is visible. Without this a recording
        /// that started or lost its connection that way waited for data indefinitely.
        /// Runs once per tick, so a sensor that is temporarily out of reach is retried
        /// every 30 s rather than hammered.
        /// </summary>
        private async Task EnsureSensorConnectedAsync(BuildingRecording recording)
        {
            if (_monitor.ActiveCO2MonitorProvider != null) return;

            var device = _monitor.SelectedDevice;
            if (device == null)
            {
                Logger.WriteToLog("RecordingManager|no sensor connection and no sensor selected - cannot reconnect");
                return;
            }

            // Never pull a different sensor into a running recording.
            if (!string.IsNullOrEmpty(recording.MonitorID) && device.Id != recording.MonitorID)
            {
                Logger.WriteToLog($"RecordingManager|selected sensor {device.DisplayName} is not this recording's sensor - not reconnecting");
                return;
            }

            Logger.WriteToLog($"RecordingManager|no sensor connection - reconnecting {device.DisplayName} for the running recording");
            await _monitor.SelectDeviceAsync(device);
        }

        // ----------------------------------------------------------------------
        // UI Helper Methods
        // ----------------------------------------------------------------------
        public string CurrentLocationDisplay
        {
            get
            {
                if (ActiveRecording == null)
                    return Localisation.RecordingNoActive;

                // Prefer user-friendly name if available
                if (!string.IsNullOrWhiteSpace(ActiveRecording.LocationName))
                    return $"{Localisation.RecordingLocationLabel}{ActiveRecording.LocationName}";

                // Otherwise fall back to OSM type + ID
                return $"{Localisation.RecordingLocationLabel}{ActiveRecording.NwrType} {ActiveRecording.NwrId}";
            }
        }

        /// <summary>
        /// Recovery Mechanism
        /// </summary>
        /// <param name="deviceId"></param>
        /// <returns></returns>
        /// <summary>
        /// Restore an active recording once the given deviceId is known/ready.
        /// This no longer reads Preferences; the caller supplies the snapshot.
        /// </summary>
        public async Task TryRecoverRecordingAfterDeviceReadyAsync(RecordingRecoverySnapshot snapshot, string deviceId, bool forceDeviceId = false)
        {
            // Auto-recovery requires the ready device to match the saved one.
            // Manual resume (forceDeviceId) trusts the user's explicit sensor choice —
            // needed because BLE ids can change across app restarts (notably on iOS).
            if (snapshot == null || (!forceDeviceId && snapshot.MonitorDeviceId != deviceId))
                return;

            string effectiveDeviceId = forceDeviceId ? deviceId : snapshot.MonitorDeviceId;

            inkBirdRecoveryDone = false;
            // Same reason as in StartRecordingAsync. Safe here too: if the first read
            // after recovery fails, MeasurementData keeps what the snapshot restored
            // rather than adopting whatever the buffer happened to hold.
            _monitor.ClearHistory();

            // Restore active recording
            ActiveRecording = new BuildingRecording
            {
                NwrId = snapshot.NwrID,
                NwrType = snapshot.NwrType,
                LocationName = snapshot.LocationName,
                Latitude = snapshot.Latitude,
                Longitude = snapshot.Longitude,
                RecordingStart = snapshot.RecordingStart,
                MeasurementData = new(),
                CO2MonitorType = snapshot.MonitorType, //TODO: currently not actually the monitorType but the searchSettings which include "All Monitors" we want the specific make of it though eventually - not important for now but should be changed
                MonitorID = effectiveDeviceId,
                DoorWindowState = snapshot.DoorWindowState,
                VentilationState = snapshot.VentilationState,
                CustomNotes = snapshot.CustomNote,                
                
            };

            foreach (var kv in snapshot.AdditionalDataByParameter)
                ActiveRecording.AdditionalDataByParameter.TryAdd(kv.Key, kv.Value);

            NeedsTrimRestore = ActiveRecording.AdditionalDataByParameter.ContainsKey("trimHigh");

            if(ActiveRecording.CO2MonitorType == CO2MonitorType.InkbirdIAMT1.ToString())
            {
                ActiveRecording.MeasurementData = snapshot.CO2Values;
            }

            //TODO: if Inkbird then we also set the Measurementdata to what we had.
            

            Logger.WriteToLog("Recovered recording after sensor ready.");

            // Start periodic loop (make sure you dispose previous _cts if any)
            _cts?.Cancel();
            _cts?.Dispose();
            _timer?.Dispose();
            _cts = new CancellationTokenSource();
            _timer = new PeriodicTimer(TimeSpan.FromSeconds(30));

            // As in StartRecordingAsync — the interval may have changed on the sensor
            // while the app was gone, and this recording resumes with whatever it reads.
            await _monitor.RefreshUpdateIntervalAsync();

            _ = RunLoopAsync(_cts.Token);
#if ANDROID
            // Deliberately no permission prompt here — recovery runs behind the resume
            // overlay and a modal dialog at this point interrupts the handoff to the
            // recording page. The service still runs; the notification just stays hidden
            // until the user has been asked once via a normal recording start.
            StartRecordingService();
#endif

            // Optionally: signal UI to navigate to recording page.
        }

        // Recovery Snapshot
        private void SaveRecoverySnapshot(BuildingRecording recording, string deviceId)
        {
            var snapshot = new RecordingRecoverySnapshot
            {
                RecordingStart = recording.RecordingStart,
                NwrID = recording.NwrId,
                NwrType = recording.NwrType,
                LocationName = recording.LocationName,
                Latitude = recording.Latitude,
                Longitude = recording.Longitude,
                MonitorType = recording.CO2MonitorType,
                MonitorDeviceId = deviceId,
                CO2Values = [.. recording.MeasurementData],
                DoorWindowState = recording.DoorWindowState,
                VentilationState = recording.VentilationState,
                CustomNote = recording.CustomNotes,
                IsTransitRecording = recording.AdditionalDataByParameter.ContainsKey("routeID"),
                AdditionalDataByParameter = new Dictionary<string, string>(recording.AdditionalDataByParameter)
            };

            CurrentSnapShot = snapshot;
            int gen = _snapshotGeneration;
            Task.Run(() =>
            {
                if (_snapshotGeneration != gen) return;
                Preferences.Set("RecordingState", JsonSerializer.Serialize(snapshot));
            });
        }

#if ANDROID
        /// <summary>
        /// Starts the foreground service that keeps the process (and with it the
        /// sensor's GATT connection) alive while the app is backgrounded.
        /// The wake lock lives inside the service itself.
        /// </summary>
        private void StartRecordingService()
        {
            if (!PersistentData.UserSettings.Instance.KeepRecordingInBackground)
            {
                Logger.WriteToLog("RecordingManager|Background recording disabled in settings, service not started");
                return;
            }

            try
            {
                var ctx = Android.App.Application.Context;
                var intent = new Android.Content.Intent(ctx, typeof(MeasurementForegroundService));
                if (OperatingSystem.IsAndroidVersionAtLeast(26))
                    ctx.StartForegroundService(intent);
                else
                    ctx.StartService(intent);
            }
            catch (Exception ex)
            {
                // Android 12+ forbids starting a foreground service from the background.
                // A recording must never fail to start just because we couldn't.
                Logger.WriteToLog("RecordingManager|StartRecordingService failed: " + ex.Message);
            }
        }

        private void StopRecordingService()
        {
            try
            {
                var ctx = Android.App.Application.Context;
                ctx.StopService(new Android.Content.Intent(ctx, typeof(MeasurementForegroundService)));
            }
            catch (Exception ex)
            {
                Logger.WriteToLog("RecordingManager|StopRecordingService failed: " + ex.Message, LogMode.Verbose);
            }
        }

        /// <summary>
        /// Brings the foreground service in line with the current setting. Called when the
        /// user flips the toggle so it takes effect on an already-running recording instead
        /// of only on the next one.
        /// </summary>
        public void ApplyBackgroundRecordingSetting()
        {
            if (!IsRecording) return;

            if (PersistentData.UserSettings.Instance.KeepRecordingInBackground)
                StartRecordingService();
            else
                StopRecordingService();
        }

        /// <summary>
        /// Asks for POST_NOTIFICATIONS once (Android 13+). The service runs and
        /// protects the process either way — this only decides whether the user
        /// gets to see the ongoing notification.
        /// </summary>
        private static async Task EnsureNotificationPermissionAsync()
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(33)) return;
            // Nothing to show a notification for if background recording is off.
            if (!PersistentData.UserSettings.Instance.KeepRecordingInBackground) return;
            if (Preferences.Get("NotificationPermissionAsked", false)) return;

            Preferences.Set("NotificationPermissionAsked", true);
            try
            {
                // Must run on the main thread — the recovery path can reach here off it.
                await MainThread.InvokeOnMainThreadAsync(
                    () => Permissions.RequestAsync<Bluetooth.AndroidPostNotificationsPermission>());
            }
            catch (Exception ex)
            {
                Logger.WriteToLog("RecordingManager|POST_NOTIFICATIONS request failed: " + ex.Message, LogMode.Verbose);
            }
        }
#endif

        public void UpdateTrimSnapshot(double low, double high)
        {
            if (!IsRecording || ActiveRecording == null) return;
            ActiveRecording.AdditionalDataByParameter["trimLow"]  = low.ToString(CultureInfo.InvariantCulture);
            ActiveRecording.AdditionalDataByParameter["trimHigh"] = high.ToString(CultureInfo.InvariantCulture);
            SaveRecoverySnapshot(ActiveRecording, ActiveRecording.MonitorID);
        }

        public void UpdateEndpointSnapshot(LocationData? endpoint)
        {
            if (!IsRecording || ActiveRecording == null) return;
            var d = ActiveRecording.AdditionalDataByParameter;
            if (endpoint != null)
            {
                d["endpointName"] = endpoint.Name;
                d["endpointLat"]  = endpoint.Latitude.ToString(CultureInfo.InvariantCulture);
                d["endpointLon"]  = endpoint.Longitude.ToString(CultureInfo.InvariantCulture);
                d["endpointType"] = endpoint.Type;
                d["endpointId"]   = endpoint.ID.ToString();
            }
            else
            {
                foreach (var key in new[] { "endpointName", "endpointLat", "endpointLon", "endpointType", "endpointId" })
                    d.Remove(key);
            }
            SaveRecoverySnapshot(ActiveRecording, ActiveRecording.MonitorID);
        }

        public void UpdateRouteSnapshot(string routeId, string routeName)
        {
            if (!IsRecording || ActiveRecording == null) return;
            var d = ActiveRecording.AdditionalDataByParameter;
            d["routeID"]   = routeId;
            d["routeName"] = routeName;
            if (d.TryGetValue("startName", out var startName))
                ActiveRecording.LocationName = $"{routeName} ({startName})";
            else
                ActiveRecording.LocationName = routeName;
            SaveRecoverySnapshot(ActiveRecording, ActiveRecording.MonitorID);
        }

        public void UpdateRecoverySnapshot(TriState doorWindowstate, TriState ventilationState, string customNote)
        {
            if (!IsRecording) return;
            CurrentSnapShot.DoorWindowState = doorWindowstate;
            CurrentSnapShot.VentilationState = ventilationState;
            CurrentSnapShot.CustomNote = customNote;
            if (ActiveRecording != null)
            {
                ActiveRecording.DoorWindowState = doorWindowstate;
                ActiveRecording.VentilationState = ventilationState;
                ActiveRecording.CustomNotes = customNote;
            }

            // Typing a note calls this on every keystroke, and each write serialises every
            // reading so far — on a long flight a sizeable write per letter. The values above
            // are live in memory at once (the 30 s measurement save picks them up too); the
            // write itself waits for a pause in typing. Losing the last second of a note to a
            // crash is acceptable.
            _snapshotWriteCts?.Cancel();
            var cts = _snapshotWriteCts = new CancellationTokenSource();
            int gen = _snapshotGeneration;
            Task.Run(async () =>
            {
                try { await Task.Delay(SnapshotWriteDelayMs, cts.Token); }
                catch (OperationCanceledException) { return; }
                // A stop or a new recording meanwhile: don't resurrect the old snapshot.
                if (_snapshotGeneration != gen) return;
                Preferences.Set("RecordingState", JsonSerializer.Serialize(CurrentSnapShot));
            });
        }

        private const int SnapshotWriteDelayMs = 1000;
        private CancellationTokenSource? _snapshotWriteCts;
    }
}
