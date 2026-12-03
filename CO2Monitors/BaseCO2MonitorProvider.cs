using IndoorCO2MapAppV2.Bluetooth;
using IndoorCO2MapAppV2.DebugTools;
using IndoorCO2MapAppV2.Enumerations;
using Plugin.BLE.Abstractions;
using Plugin.BLE.Abstractions.Contracts;
using System;
using System.Collections.Generic;
using System.Text;

public abstract class BaseCO2MonitorProvider : IAsyncDisposable
{
    protected const int RetryCount = 5;
    protected const int RetryDelayMs = 400;

    public IDevice? ActiveDevice { get; protected set; }

    public int CurrentCO2Value { get; protected set; }

    //public int MeasurementIntervalInSeconds { get; protected set; } = 60;

    public bool IsInitialized =>
        ActiveDevice != null &&
        ActiveDevice.State == DeviceState.Connected &&
        IsGattValid();

    protected abstract bool IsGattValid();

    public async Task<bool> EnsureConnectionIsValidAsync()
    {
        Logger.WriteToLog($"EnsureConnection: IsGattValid={IsGattValid()}, DeviceState={ActiveDevice?.State}", LogMode.Verbose);
        // 1. If valid, nothing to do
        if (IsInitialized)
            return true;

        // If no device assigned, cannot recover
        if (ActiveDevice == null)
            return false;

        // 2. Try reconnect if needed
        if (ActiveDevice.State != DeviceState.Connected)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                await BLEDeviceManager.Instance._adapter.ConnectToDeviceAsync(ActiveDevice, cancellationToken: cts.Token);
            }
            catch (OperationCanceledException)
            {
                Logger.WriteToLog("EnsureConnectionIsValidAsync: ConnectToDeviceAsync timed out after 12s");
                return false;
            }
            catch
            {
                return false;
            }
        }

        
        return await InitializeAsync(ActiveDevice);
    }

    protected static async Task<IService?> TryGetServiceAsync(IDevice device, Guid uuid)
    {
        if (device == null) return null;
        for (int i = 0; i < RetryCount; i++)
        {
            var svc = await device.GetServiceAsync(uuid);
            if (svc != null)
            {
                Logger.WriteToLog($"TryGetServiceAsync: found {uuid} on attempt {i + 1}", LogMode.Verbose);
                return svc;
            }
            Logger.WriteToLog($"TryGetServiceAsync: attempt {i + 1}/{RetryCount} failed for {uuid}", LogMode.Verbose);
            await Task.Delay(RetryDelayMs);
        }
        Logger.WriteToLog($"TryGetServiceAsync: FAILED all {RetryCount} attempts for {uuid}");
        return null;
    }

    protected static async Task<ICharacteristic?> TryGetCharacteristicAsync(IService service, Guid uuid)
    {
        for (int i = 0; i < RetryCount; i++)
        {
            ICharacteristic? chr;
            try
            {
                chr = await service.GetCharacteristicAsync(uuid);
                if (chr != null)
                {
                    Logger.WriteToLog($"TryGetCharacteristicAsync: found {uuid} on attempt {i + 1}", LogMode.Verbose);
                    return chr;
                }
                Logger.WriteToLog($"TryGetCharacteristicAsync: attempt {i + 1}/{RetryCount} returned null for {uuid}", LogMode.Verbose);
            }
            catch (Exception e)
            {
                Logger.WriteToLog($"TryGetCharacteristicAsync: attempt {i + 1}/{RetryCount} exception for {uuid}: {e.Message}");
            }

            await Task.Delay(RetryDelayMs);
        }
        Logger.WriteToLog($"TryGetCharacteristicAsync: FAILED all {RetryCount} attempts for {uuid}");
        return null;
    }

    public abstract Task<bool> InitializeAsync(IDevice device);
    public async Task<int> ReadCurrentCO2SafeAsync()
    {
        if (!await EnsureConnectionIsValidAsync())
            return 0;

        return await DoReadCurrentCO2Async();
    }

    protected abstract Task<int> DoReadCurrentCO2Async();

    public async Task<int> ReadUpdateIntervalSafeAsync()
    {
        if (!await EnsureConnectionIsValidAsync())
            return -1;

        return await DoReadUpdateIntervalAsync();
    }

    protected abstract Task<int> DoReadUpdateIntervalAsync();


    /// <param name="sinceUnixMs">
    /// Recording start (UTC ms). Providers that know when each reading was taken return the
    /// readings taken at or after it, so the series only grows. Without it, or for sensors
    /// with no timing information, they return the last <paramref name="amountOfMinutes"/>,
    /// whose first reading slides in and out as the sensor stores new ones.
    /// </param>
    public async Task<ushort[]?> ReadHistorySafeAsync(ushort amountOfMinutes, int sensorUpdateInterval, long? sinceUnixMs = null)
    {
        if (!await EnsureConnectionIsValidAsync())
            return null;

        return await DoReadHistoryAsync(amountOfMinutes, sensorUpdateInterval, sinceUnixMs);
    }
    protected abstract Task<ushort[]?> DoReadHistoryAsync(ushort amountOfMinutes, int sensorUpdateInterval, long? sinceUnixMs);

    /// <summary>
    /// Tears the provider down and — crucially — actually closes the GATT connection.
    /// Sealed on purpose: this used to be virtual and defaulted to doing nothing, so
    /// every provider that didn't override it (Aranet, Airvalent) left the link open,
    /// and the stale handle then obstructed the next connect. Subclasses hook
    /// <see cref="OnTearDownAsync"/> instead.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        // Capture before teardown — some implementations null ActiveDevice on the way out.
        var device = ActiveDevice;

        try
        {
            await OnTearDownAsync();
        }
        catch (Exception ex)
        {
            Logger.WriteToLog($"{GetType().Name}|OnTearDownAsync failed: {ex.Message}");
        }

        if (device != null)
        {
            try
            {
                await BLEDeviceManager.Instance._adapter.DisconnectDeviceAsync(device);
            }
            catch (Exception ex)
            {
                Logger.WriteToLog($"{GetType().Name}|DisconnectDeviceAsync failed: {ex.Message}", LogMode.Verbose);
            }
        }

        ActiveDevice = null;
    }

    /// <summary>
    /// Provider-specific cleanup (notifications, cached handles, pending reads).
    /// The base class handles the disconnect afterwards.
    /// </summary>
    protected virtual Task OnTearDownAsync() => Task.CompletedTask;
}

