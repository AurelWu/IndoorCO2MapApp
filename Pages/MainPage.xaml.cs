using CommunityToolkit.Maui.Views;
using IndoorCO2MapAppV2.Bluetooth;
using IndoorCO2MapAppV2.DebugTools;
using IndoorCO2MapAppV2.ExtensionMethods;
using IndoorCO2MapAppV2.Pages;
using IndoorCO2MapAppV2.PersistentData;
using IndoorCO2MapAppV2.Popups;
using IndoorCO2MapAppV2.Recording;
using IndoorCO2MapAppV2.Resources.Strings;
using IndoorCO2MapAppV2.Spatial;
using IndoorCO2MapAppV2.Utility;
using IndoorCO2MapAppV2.ViewModels;
using Microsoft.Maui.Controls;
using System.Collections.Specialized;
using System.Globalization;
using System.Threading.Tasks;
using CommunityToolkit.Maui.Extensions;

#if !WINDOWS
using Mapsui;
using Mapsui.Layers;
using Mapsui.Nts;
using Mapsui.Projections;
using Mapsui.Tiling;
#endif

namespace IndoorCO2MapAppV2.Pages
{
    //TODO: LocationPicker => picking something doesnt actually do anything yet I think, need to store

    public partial class MainPage : AppPage
    {
        public static bool PendingSuccessBanner { get; set; }

        private readonly MainPageViewModel _mainPageViewModel;
        private bool _initialRefreshDone = false;
        private bool _permissionsRequested = false;

        private bool sortAlphabetical = false;
        private bool _recoveryInProgress = false;
        private bool _returningToRecording;

        // Auto-recovery keeps looking for this long before falling back to manual resume.
        // Duty-cycled scanning: RecoveryScanMs on, RecoveryPauseMs off, repeat.
        private static readonly TimeSpan RecoveryBudget = TimeSpan.FromMinutes(10);
        private const int RecoveryScanMs = 40000;
        private const int RecoveryPauseMs = 20000;

        private IDispatcherTimer? _recoveryCountdownTimer;
        private IDispatcherTimer? _co2liveValueUpdateTimer;
        private CancellationTokenSource? _gpsCts;
        private CancellationTokenSource? _recoveryCts;
        private List<BluetoothDeviceModel> _filteredDevices = [];
        // Set while code rather than the user moves the picker, so SelectedIndexChanged
        // doesn't turn a resync into another connect.
        private bool _programmaticPickerChange;

        private bool pageActive = true;
        private int _transitSearchRange = 250;
#if !WINDOWS
        private Mapsui.UI.Maui.MapControl? _routePreviewMap;
#endif


        public MainPage()
        {
            InitializeComponent();
            VersionLabel.Text = $"Version {AppInfo.Current.VersionString} ({AppInfo.Current.BuildString})";
            _mainPageViewModel = new MainPageViewModel();
            BindingContext = _mainPageViewModel;

            RebuildDevicePicker();
            CO2MonitorPicker.SelectedIndexChanged += DevicePicker_SelectedIndexChanged;
            // Whatever connects a sensor — the picker, recovery, resume, the reconnect timer —
            // the picker follows it. Only a scan used to move it, so it could show one sensor
            // while another was in use.
            _mainPageViewModel.Sensor.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(SensorViewModel.SelectedDevice))
                    MainThread.BeginInvokeOnMainThread(RebuildDevicePicker);
            };

            sortAlphabetical = UserSettings.Instance.SortBuildingsAlphabetical;

            _mainPageViewModel.Transit.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(TransitSearchViewModel.SelectedRouteGeometry) ||
                    e.PropertyName == nameof(TransitSearchViewModel.ShowRoutePreview) ||
                    e.PropertyName == nameof(TransitSearchViewModel.SelectedStation))
                    MainThread.BeginInvokeOnMainThread(RebuildRoutePreview);
            };
        }

        private void RebuildRoutePreview()
        {
            var geometry = _mainPageViewModel.Transit.SelectedRouteGeometry;
            if (!_mainPageViewModel.Transit.ShowRoutePreview || geometry == null)
            {
                RoutePreviewContainer.Content = null;
                return;
            }
#if !WINDOWS
            if (geometry.Points.Count < 2)
            {
                RoutePreviewContainer.Content = null;
                return;
            }

            var map = new Mapsui.Map();
            map.Widgets.Clear();
            map.Navigator.RotationLock = true;
            map.Navigator.PanLock = true;
            map.Navigator.ZoomLock = true;
            map.Layers.Add(OsmTileSource.Create());

            // Parse route color (fallback purple)
            var routeColor = Mapsui.Styles.Color.FromArgb(255, 81, 43, 212);
            if (!string.IsNullOrEmpty(geometry.Color))
            {
                try
                {
                    var hex = geometry.Color.TrimStart('#');
                    if (hex.Length == 6)
                    {
                        int r = Convert.ToInt32(hex[..2], 16);
                        int g = Convert.ToInt32(hex[2..4], 16);
                        int b = Convert.ToInt32(hex[4..6], 16);
                        routeColor = Mapsui.Styles.Color.FromArgb(255, r, g, b);
                    }
                }
                catch { }
            }

            // Route polyline via NTS LineString
            var coords = geometry.Points
                .Select(p =>
                {
                    var (mx, my) = SphericalMercator.FromLonLat(p.Lon, p.Lat);
                    return new NetTopologySuite.Geometries.Coordinate(mx, my);
                }).ToArray();

            var line = new NetTopologySuite.Geometries.GeometryFactory().CreateLineString(coords);
            var routeFeature = new GeometryFeature { Geometry = line };
            routeFeature.Styles.Add(new Mapsui.Styles.VectorStyle
            {
                Line = new Mapsui.Styles.Pen(routeColor, 3)
            });
            map.Layers.Add(new MemoryLayer { Name = "Route", Features = [routeFeature], Style = null });

            // Start station pin
            var startStation = _mainPageViewModel.Transit.SelectedStation;
            if (startStation != null)
            {
                var (sx, sy) = SphericalMercator.FromLonLat(startStation.Longitude, startStation.Latitude);
                var startPin = new PointFeature(new MPoint(sx, sy));
                startPin.Styles.Add(new Mapsui.Styles.SymbolStyle
                {
                    SymbolType  = Mapsui.Styles.SymbolType.Ellipse,
                    Fill        = new Mapsui.Styles.Brush(Mapsui.Styles.Color.FromArgb(255, 81, 43, 212)),
                    Outline     = new Mapsui.Styles.Pen(Mapsui.Styles.Color.White, 2),
                    SymbolScale = 0.6
                });
                map.Layers.Add(new MemoryLayer { Name = "Station", Features = [startPin], Style = null });
            }

            // Fit to route bounds with padding
            var minLon = geometry.Points.Min(p => p.Lon);
            var maxLon = geometry.Points.Max(p => p.Lon);
            var minLat = geometry.Points.Min(p => p.Lat);
            var maxLat = geometry.Points.Max(p => p.Lat);
            var (x0, y0) = SphericalMercator.FromLonLat(minLon, minLat);
            var (x1, y1) = SphericalMercator.FromLonLat(maxLon, maxLat);
            double padX = (x1 - x0) * 0.05;
            double padY = (y1 - y0) * 0.05;
            map.Navigator.ZoomToBox(new MRect(x0 - padX, y0 - padY, x1 + padX, y1 + padY), MBoxFit.Fit);

            _routePreviewMap = new Mapsui.UI.Maui.MapControl { Map = map, IsEnabled = false };
            RoutePreviewContainer.Content = _routePreviewMap;
#else
            RoutePreviewContainer.Content = geometry != null ? new Label
            {
                Text = $"Route: {geometry.Points.Count} points (map not available on Windows)",
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center,
                FontSize = 12
            } : null;
#endif
        }


        private async Task SearchBuildingsAsync()
        {
            await _mainPageViewModel.BuildingSearch.SearchBuildingsAsync();
        }

        protected override async void OnAppearing()
        {
            base.OnAppearing();
            pageActive = true;
            // Sync the route-preview setting so it updates when user navigates back from Settings
            _mainPageViewModel.Transit.ShowRoutePreview = UserSettings.Instance.ShowRoutePreview;

            NewsBadge.IsVisible = NewsViewModel.HasUnreadNews && UserSettings.Instance.ShowNewsNotification;
            _ = NewsViewModel.CheckForNewNewsAsync().ContinueWith(_ =>
                MainThread.BeginInvokeOnMainThread(() =>
                    NewsBadge.IsVisible = NewsViewModel.HasUnreadNews
                                          && UserSettings.Instance.ShowNewsNotification));

            // Reset the recovery overlay to a clean state on every appearance, then show it
            // immediately if a snapshot exists — before the permission block runs — so the
            // user sees feedback right away instead of a blank screen.
            // This is where the overlay gets torn down after a successful recovery: it stays
            // up across the hand-off to the recording page (see OnDisappearing) and is only
            // cleared once we are genuinely back on this page.
            MainScrollView.IsEnabled = true;
            RecoveryAbortButton.IsVisible = true;
            RecoveryStatusLabel.Text = Localisation.MainMenuResumingRecording;
            RecoveryOverlay.IsVisible = RecoveryManager.Instance.LoadSnapshot() != null;

            // Request permissions FIRST so BT is authorised before recovery/scan runs.
            // On iOS the CBCentralManager starts as Unknown until permission is granted;
            // recovery and scan attempts before that point silently find nothing.
            // _permissionsRequested ensures this block only runs once on first launch.
            if (!_permissionsRequested)
            {
                _permissionsRequested = true;

                var locationService = LocationServicePlatformProvider.CreateOrUse();
                if (!await locationService.HasLocationPermissionAsync())
                    await locationService.RequestLocationPermissionAsync();

                var btHelper = BluetoothPlatformProvider.CreateOrUse();
                if (!btHelper.CheckPermissions())
                    await btHelper.RequestPermissionsAsync();

                await StatusViewModel.Instance.RefreshNowAsync();

                // No GPS fix here. Awaiting one (Best accuracy, 10 s timeout) held up the
                // sensor scan below by several seconds on every cold start. GpsRefreshLoopAsync,
                // started at the end of this method, requests the first fix immediately on its
                // first iteration, so GPS still starts straight away — alongside the scan.
            }

            // A recording still running in this process is not one to recover. Its snapshot
            // exists for as long as any recording runs, so after the app was closed and
            // reopened (the foreground service keeps the process alive, but the window and
            // this page are rebuilt) recovery used to rescan, reselect and reconnect the
            // sensor under the live loop, then replace the live recording with one rebuilt
            // from the snapshot. Return to it instead.
            if (RecordingManager.Instance.IsRecording)
            {
                if (_returningToRecording) return;
                _returningToRecording = true;

                bool isTransit = RecordingManager.Instance.ActiveRecording?
                    .AdditionalDataByParameter.ContainsKey("routeID") == true;
                Logger.WriteToLog($"OnAppearing: recording already active, returning to it ({(isTransit ? "transit" : "building")})");

                // Navigate once OnAppearing has returned rather than from inside it: in a field
                // log this branch ran twice for one reopen, and the page then missed its next
                // OnAppearing. The overlay put up above (a running recording always has a
                // snapshot) is cleared afterwards — this isn't a recovery, and it used to stay
                // up and greet the user as "Resuming recording…" after the recording ended.
                // Cleared after a short delay, not at once, so the hand-off doesn't flash a
                // bare main menu (GoToAsync returns before the destination page is drawn).
                Dispatcher.Dispatch(async () =>
                {
                    try
                    {
                        await NavigateAsync(isTransit ? "///transit" : "///building");
                        await Task.Delay(500);
                    }
                    catch (Exception ex)
                    {
                        Logger.WriteToLog($"OnAppearing: returning to the recording failed: {ex.Message}");
                    }
                    finally
                    {
                        RecoveryOverlay.IsVisible = false;
                        MainScrollView.IsEnabled = true;
                        _returningToRecording = false;
                    }
                });
                return;
            }

            bool recovered = false;
            if (!_recoveryInProgress)
            {
                _recoveryInProgress = true;
                _recoveryCts = new CancellationTokenSource();
                try
                {
                    RecoveryOverlay.IsVisible = true;
                    MainScrollView.IsEnabled = false;
                    recovered = await TryRecoverRecordingAsync(_recoveryCts.Token);
                }
                catch (OperationCanceledException)
                {
                    Logger.WriteToLog("Recovery aborted by user");
                    ManualResumeButton.IsVisible = true;
                }
                catch (Exception ex)
                {
                    Logger.WriteToLog($"TryRecoverRecordingAsync failed: {ex.Message}");
                    ManualResumeButton.IsVisible = true;
                }
                finally
                {
                    StopRecoveryCountdown();
                    // On success we have already navigated, but GoToAsync returns before the
                    // destination page is inflated and rendered. Tearing the overlay down here
                    // would expose a bare main menu for that window, which reads as a failed
                    // recovery. Leave it up; OnDisappearing clears it once the page is actually on.
                    if (!recovered)
                    {
                        RecoveryOverlay.IsVisible = false;
                        MainScrollView.IsEnabled = true;
                    }
                    _recoveryCts.Dispose();
                    _recoveryCts = null;
                    _recoveryInProgress = false;
                }
            }
            _mainPageViewModel.Settings.EnablePreRecording = false;
            StartCo2TimerOnce();
            _ = _mainPageViewModel.RefreshHasRecordingsAsync();

            if (PendingSuccessBanner)
            {
                PendingSuccessBanner = false;
                _mainPageViewModel.BuildingSearch.SelectedBuilding = null;
                _mainPageViewModel.BuildingSearch.FilterText = "";
                _mainPageViewModel.Transit.SelectedStation = null;
                _mainPageViewModel.Transit.SelectedRoute = null;
                _mainPageViewModel.Transit.RouteFilterText = "";
                _ = ShowSuccessBannerAsync();
            }

            // GAP 3: only do the initial sensor scan when there was no recording to recover.
            // If recovery was attempted (whether it succeeded or failed), the BLE throttle
            // may already be close to its limit — skip the scan to avoid competing.
            // ManualResumeButton.IsVisible == true means recovery was tried but failed.
            // Also skip if the sensor is already connected (e.g. returning from a recovered recording
            // that was just submitted/aborted) — the live timer handles refresh from here.
            // _recoveryInProgress also guards a re-entrant OnAppearing: a scan started here
            // would clear the device list that an in-flight recovery is depending on.
            if (!_initialRefreshDone && !recovered && !_recoveryInProgress
                && !_mainPageViewModel.Sensor.IsDeviceConnected)
            {
                _initialRefreshDone = true;
                OnRefreshSensorListClicked(RefreshButton, EventArgs.Empty);
            }

            _gpsCts?.Cancel();
            _gpsCts = new CancellationTokenSource();
            _ = GpsRefreshLoopAsync(_gpsCts.Token);
        }

        private async Task ShowSuccessBannerAsync()
        {
            SuccessBanner.TranslationY = -100;
            SuccessBanner.IsVisible = true;
            await SuccessBanner.TranslateTo(0, 0, 300, Easing.CubicOut);
            await Task.Delay(2500);
            await SuccessBanner.TranslateTo(0, -100, 300, Easing.CubicIn);
            SuccessBanner.IsVisible = false;
        }

        protected override async void OnDisappearing()
        {
            base.OnDisappearing();
            pageActive = false;
            _gpsCts?.Cancel();
            _gpsCts = null;

            // Deliberately NOT clearing the recovery overlay here. For Shell ///-navigation
            // this fires when the route is committed, which is before the destination page
            // is inflated — hiding it here flashes a bare main menu on slow builds, which is
            // the exact bug this is meant to avoid. OnAppearing owns the reset instead.
        }

        private async Task GpsRefreshLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try { await _mainPageViewModel.BuildingSearch.GetGpsAsync(); } catch { }
                int delaySecs = _mainPageViewModel.BuildingSearch.HasValidGPS ? 60 : 15;
                try { await Task.Delay(TimeSpan.FromSeconds(delaySecs), ct); }
                catch (OperationCanceledException) { break; }
            }
        }

        protected async Task<bool> TryRecoverRecordingAsync(CancellationToken ct = default)
        {
            ManualResumeButton.IsVisible = false;
            var recoveryManager = RecoveryManager.Instance;
            recoveryManager.Initialize(BLEDeviceManager.Instance._adapter, RecordingManager.Instance);

            var snapshot = recoveryManager.LoadSnapshot();
            if (snapshot == null) return false;

            // Claim the initial scan up front, not at Stage 2. A re-entrant OnAppearing that
            // lands during the Bluetooth wait below would otherwise fire its own scan, and
            // StartScanAsync clears the device list out from under this one.
            _initialRefreshDone = true;

            // The whole attempt — Bluetooth wait included — is capped at RecoveryBudget.
            var deadline = DateTime.UtcNow + RecoveryBudget;
            var targetId = snapshot.MonitorDeviceId;

            // Stage 1: wait for BT to be confirmed ready by StatusViewModel (max 30s)
            RecoveryStatusLabel.Text = Localisation.RecoveryWaitingForInit;
            await WaitForBluetoothReadyForRecoveryAsync(TimeSpan.FromSeconds(30), ct);

            // Stage 2: keep scanning until the budget runs out. Duty-cycled rather than
            // continuous — a sensor coming into range is still caught within about a
            // minute, at a fraction of the radio-on time, and one scan start per minute
            // stays well clear of Android's 5-starts-per-30s throttle.
            StartRecoveryCountdown(deadline);

            int attempt = 0;
            while (DateTime.UtcNow < deadline)
            {
                attempt++;
                Logger.WriteToLog($"TryRecoverRecordingAsync: scan attempt {attempt} for '{targetId}'");

                // Race the scan against cancellation — StartScanAsync has no external CT support
                try
                {
                    var scanTask = _mainPageViewModel.Sensor.StartScanAsync(
                        _mainPageViewModel.Sensor.SelectedMonitorType, scanDurationMs: RecoveryScanMs);
                    // Await the winner, not just WhenAny — WhenAny alone never rethrows, which
                    // made the permission-denied filter below unreachable.
                    var winner = await Task.WhenAny(scanTask, Task.Delay(Timeout.Infinite, ct));
                    await winner;
                }
                catch (Exception ex) when (IsBtPermissionDenied(ex))
                {
                    // Not worth retrying — the permission won't appear on its own.
                    Logger.WriteToLog($"TryRecoverRecordingAsync: BT permission denied — {ex.Message}");
                    ManualResumeButton.IsVisible = true;
                    return false;
                }
                ct.ThrowIfCancellationRequested();

                var foundDevice = await FindRecoveryTargetAsync(targetId);
                if (foundDevice != null)
                {
                    await _mainPageViewModel.Sensor.SelectDeviceAsync(foundDevice);
                    if (CO2Monitors.CO2MonitorManager.Instance.ActiveCO2MonitorProvider != null)
                    {
                        await RecordingManager.Instance.TryRecoverRecordingAfterDeviceReadyAsync(snapshot, targetId);
                        var snapshot2 = recoveryManager.LoadSnapshot();
                        // Navigation is committed well before the page is inflated, so switch the
                        // overlay to its final state and take the abort button away first.
                        StopRecoveryCountdown();
                        RecoveryStatusLabel.Text = Localisation.RecoveryOpeningRecording;
                        RecoveryAbortButton.IsVisible = false;
                        await NavigateAsync(snapshot2?.IsTransitRecording == true ? "///transit" : "///building");
                        return true;
                    }

                    // Found but the connection didn't come up — retry rather than give up.
                    Logger.WriteToLog($"TryRecoverRecordingAsync: attempt {attempt} connected to nothing, retrying");
                }

                if (DateTime.UtcNow >= deadline) break;
                await Task.Delay(RecoveryPauseMs, ct);
            }

            Logger.WriteToLog($"Automatic Recovery failed after {attempt} attempts, showing manual resume button");
            ManualResumeButton.IsVisible = true;
            return false;
        }

        /// <summary>
        /// Looks for the recovery target in the scan results, then in the system's
        /// connected/paired list as a fallback.
        /// </summary>
        private async Task<BluetoothDeviceModel?> FindRecoveryTargetAsync(string targetId)
        {
            var foundDevice = FindDeviceInScanResults(targetId);

            if (foundDevice == null)
            {
                // Devices are appended via BeginInvokeOnMainThread, so one seen in the final
                // moments of the scan may not be in the collection yet — let the queue drain.
                await Task.Yield();
                foundDevice = FindDeviceInScanResults(targetId);
            }

            if (foundDevice == null)
            {
                // Last resort: an already-bonded sensor may never re-advertise during the scan.
                foundDevice = FindPairedDevice(targetId);
                if (foundDevice != null)
                    Logger.WriteToLog($"TryRecoverRecordingAsync: '{targetId}' not seen in scan, using paired device");
            }

            return foundDevice;
        }

        /// <summary>
        /// Ticks the overlay label once a second. Without this the text would only change
        /// between scan windows and the overlay would look hung for a 10 minute search.
        /// </summary>
        private void StartRecoveryCountdown(DateTime deadline)
        {
            StopRecoveryCountdown();

            void Render()
            {
                var remaining = deadline - DateTime.UtcNow;
                if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
                RecoveryStatusLabel.Text = string.Format(
                    Localisation.RecoverySearchingWithTimeLeft,
                    $"{(int)remaining.TotalMinutes}:{remaining.Seconds:00}");
            }

            Render();
            _recoveryCountdownTimer = Dispatcher.CreateTimer();
            _recoveryCountdownTimer.Interval = TimeSpan.FromSeconds(1);
            _recoveryCountdownTimer.Tick += (_, _) => Render();
            _recoveryCountdownTimer.Start();
        }

        private void StopRecoveryCountdown()
        {
            _recoveryCountdownTimer?.Stop();
            _recoveryCountdownTimer = null;
        }

        private BluetoothDeviceModel? FindDeviceInScanResults(string targetId) =>
            _mainPageViewModel.Sensor.Devices.FirstOrDefault(d =>
                d.Id.Equals(targetId, StringComparison.OrdinalIgnoreCase) ||
                d.Name.Equals(targetId, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Falls back to the system's connected/paired list, mirroring the lookup in
        /// RecoveryManager.TryFindDeviceAsync. Covers a bonded sensor that never
        /// re-advertises during the scan window.
        /// </summary>
        private static BluetoothDeviceModel? FindPairedDevice(string targetId)
        {
            try
            {
                var match = BLEDeviceManager.Instance._adapter
                    .GetSystemConnectedOrPairedDevices()
                    .FirstOrDefault(d =>
                        d.Id.ToString().Equals(targetId, StringComparison.OrdinalIgnoreCase) ||
                        (d.Name?.Equals(targetId, StringComparison.OrdinalIgnoreCase) ?? false));

                return match == null ? null : new BluetoothDeviceModel(match);
            }
            catch (Exception ex)
            {
                Logger.WriteToLog("MainPage|FindPairedDevice failed: " + ex.Message);
                return null;
            }
        }

        private async Task WaitForBluetoothReadyForRecoveryAsync(TimeSpan timeout, CancellationToken ct = default)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                if (!StatusViewModel.Instance.IsInitializing && StatusViewModel.Instance.IsBluetoothOn)
                    return;
                await Task.Delay(500, ct);
            }
            Logger.WriteToLog("WaitForBluetoothReadyForRecoveryAsync: timed out");
        }

        private static bool IsBtPermissionDenied(Exception ex)
        {
#if ANDROID
            return ex is Java.Lang.SecurityException;
#else
            return false;
#endif
        }

        private void OnAbortRecoveryClicked(object sender, EventArgs e)
        {
            // Update UI immediately for instant feel;
            // the finally block in OnAppearing will confirm the same state.
            // Snapshot is kept so the user can still manually resume.
            RecoveryOverlay.IsVisible = false;
            MainScrollView.IsEnabled = true;
            ManualResumeButton.IsVisible = true;
            _recoveryCts?.Cancel();
        }


        private void OnTransitSearchRangeChanged(object sender, CheckedChangedEventArgs e)
        {
            if (!e.Value) return;
            if (_mainPageViewModel == null) return;
            if (sender == TransitRadioButton250m) _transitSearchRange = 250;
            if (sender == TransitRadioButton500m) _transitSearchRange = 500;
        }

        private void OnSearchRangeChanged(object sender, CheckedChangedEventArgs e)
        {
            if (!e.Value) return; // only when checked
            if (_mainPageViewModel == null) return; // fires during InitializeComponent before assignment

            if (sender == RadioButton100m)
                _mainPageViewModel.BuildingSearch.Range=100;

            if (sender == RadioButton250m)
                _mainPageViewModel.BuildingSearch.Range = 250;
        }

        private void DevicePicker_SelectedIndexChanged(object? sender, EventArgs e)
        {
            if (_programmaticPickerChange) return;

            int index = CO2MonitorPicker.SelectedIndex;

            if (index >= 0 && index < _filteredDevices.Count)
            {
                var device = _filteredDevices[index];
                _mainPageViewModel.Sensor.SelectDeviceAsync(device).SafeFireAndForget("DevicePicker_SelectedIndexChanged|_mainPageViewModel.Sensor.SelectDeviceAsync");
            }
        }

        private void OnRefreshSensorListClicked(object sender, EventArgs e)
        {
            RefreshSensorListAsync().SafeFireAndForget("OnRefreshSensorListClicked|RefreshSensorListAsync");
        }

        private void OnSmartHomeInfoTapped(object sender, EventArgs e)
        {
#if !WINDOWS
            this.ShowPopupAsync(new SmarthomeInfoPopUp()).SafeFireAndForget("OnSmartHomeInfoTapped");
#endif
        }

        //TODO: add filter from settings (not just type but also explicit string)
        private async Task RefreshSensorListAsync()
        {
            var sensor = _mainPageViewModel.Sensor;

            // React to each sensor as it is heard, rather than only after the scan — which
            // always runs Plugin.BLE's full 10 s:
            // - "stop at first sensor" setting (any platform): end the scan. The end-of-scan
            //   logic below then connects, so scanning and connecting never overlap.
            // - otherwise, on iOS: connect to the first sensor straight away. It is the same one
            //   the end-of-scan logic would pick (it takes the first discovered), and the scan
            //   keeps running so people with several sensors still get all of them listed.
            //   Not on Android: connecting during an active scan causes GATT 133 failures on
            //   some phones.
            bool stopAtFirst = UserSettings.Instance.StopScanAtFirstSensor;
            bool connectEarly = !stopAtFirst && DeviceInfo.Platform == DevicePlatform.iOS;
            bool connectedEarly = false;
            using var scanCts = new CancellationTokenSource();

            void OnDeviceAdded(object? s, NotifyCollectionChangedEventArgs e)
            {
                if (e.Action != NotifyCollectionChangedAction.Add || e.NewItems == null) return;
                var found = e.NewItems.OfType<BluetoothDeviceModel>().FirstOrDefault(PassesSensorFilter);
                if (found == null) return;

                if (stopAtFirst)
                {
                    Logger.WriteToLog($"RefreshSensorListAsync: '{found.Name}' found, stopping scan (StopScanAtFirstSensor)");
                    scanCts.Cancel();
                    return;
                }
                if (!connectEarly) return;

                // Let the list fill in live, so a second sensor can be picked mid-scan.
                RebuildDevicePicker();
                if (connectedEarly || sensor.SelectedDevice != null) return;

                connectedEarly = true;
                Logger.WriteToLog($"RefreshSensorListAsync: connecting to '{found.Name}' while the scan continues");
                SetPickerIndex(_filteredDevices.FindIndex(d => d.Id == found.Id));
                sensor.SelectDeviceAsync(found).SafeFireAndForget("RefreshSensorListAsync|early SelectDeviceAsync");
            }

            sensor.Devices.CollectionChanged += OnDeviceAdded;
            try
            {
                await sensor.StartScanAsync(sensor.SelectedMonitorType, cancellationToken: scanCts.Token);

                // Auto-retry once if nothing found — sensor may not have been advertising.
                // Wait 3 s before retrying to avoid Android BLE scan throttle (5 starts / 30 s).
                if (sensor.Devices.Count == 0)
                {
                    Logger.WriteToLog("RefreshSensorListAsync: no devices found, retrying scan...");
                    await CommunityToolkit.Maui.Alerts.Toast.Make(Localisation.ToastNoSensorsRetrying).Show();
                    await Task.Delay(3000);
                    await sensor.StartScanAsync(
                        sensor.SelectedMonitorType,
                        clearBeforeScan: false,
                        cancellationToken: scanCts.Token);
                }
            }
            finally
            {
                sensor.Devices.CollectionChanged -= OnDeviceAdded;
            }

            RebuildDevicePicker();
            if (_filteredDevices.Count == 0) return;

            // Keep the sensor in use if this scan found it again; otherwise take the first one
            // found. This used to force index 0 after every scan — with two sensors in range
            // that is discovery order, a coin flip that silently dropped the one in use — and
            // selected it twice, the second time via the picker event.
            if (IndexOfCurrentSensor() >= 0)
            {
                // StartScanAsync zeroed the live values; re-read them for the sensor we kept.
                await _mainPageViewModel.Sensor.RefreshLiveCO2Async();
                await _mainPageViewModel.Sensor.RefreshUpdateIntervalAsync();
                return;
            }

            SetPickerIndex(0);
            _mainPageViewModel.Sensor.SelectDeviceAsync(_filteredDevices[0]).SafeFireAndForget("RefreshSensorListAsync|_mainPageViewModel.Sensor.SelectDeviceAsync");
        }

        /// <summary>
        /// Rebuilds the sensor picker and points it at the sensor in use. The picker isn't
        /// bound to the manager, so this is what keeps the two in step: the items and
        /// <see cref="_filteredDevices"/> are always built together — the constructor used to
        /// fill only the items, so on a page rebuilt after the app was reopened every pick was
        /// silently ignored — and the selection follows the connection.
        /// </summary>
        private void RebuildDevicePicker()
        {
            _filteredDevices = _mainPageViewModel.Sensor.Devices
                .Where(PassesSensorFilter)
                .ToList();

            // The sensor in use always gets a row, even when it isn't in this scan's results:
            // recovery can connect a paired sensor that never advertised, and the picker must
            // be able to show what is actually connected.
            var current = _mainPageViewModel.Sensor.SelectedDevice;
            if (current != null && IndexOfCurrentSensor() < 0)
                _filteredDevices.Add(current);

            _programmaticPickerChange = true;
            try
            {
                CO2MonitorPicker.ItemsSource = _filteredDevices.Select(d => d.DisplayName).ToList();
                CO2MonitorPicker.SelectedIndex = IndexOfCurrentSensor();
            }
            finally
            {
                _programmaticPickerChange = false;
            }
        }

        /// <summary>The sensor-name filter from Settings; an empty filter passes everything.</summary>
        private static bool PassesSensorFilter(BluetoothDeviceModel device)
        {
            var sf = UserSettings.Instance.SensorFilter?.Trim() ?? "";
            return string.IsNullOrEmpty(sf) ||
                   device.Name.Contains(sf, StringComparison.OrdinalIgnoreCase);
        }

        private void SetPickerIndex(int index)
        {
            _programmaticPickerChange = true;
            try { CO2MonitorPicker.SelectedIndex = index; }
            finally { _programmaticPickerChange = false; }
        }

        /// <summary>
        /// Picker index of the sensor the manager is bound to, or -1. Matched by Id: a rescan
        /// wraps the same sensor in a new device object.
        /// </summary>
        private int IndexOfCurrentSensor()
        {
            var id = _mainPageViewModel.Sensor.SelectedDevice?.Id;
            return id == null ? -1 : _filteredDevices.FindIndex(d => d.Id == id);
        }

        private void OnSearchBuildingsClicked(object sender, EventArgs e)
        {
            SearchBuildingsAsync().SafeFireAndForget("OnSearchBuildingsClicked|SearchBuildingsAsync");
        }

        private void OnSearchTransitClicked(object sender, EventArgs e)
        {
            SearchTransitAsync().SafeFireAndForget("OnSearchTransitClicked|SearchTransitAsync");
        }

        private async Task SearchTransitAsync()
        {
            await _mainPageViewModel.BuildingSearch.GetGpsAsync();
            if (!_mainPageViewModel.BuildingSearch.HasValidGPS)
            {
                _mainPageViewModel.Transit.Status = Localisation.GpsNoValidDataYet;
                _mainPageViewModel.Transit.AirportStatus = Localisation.GpsNoValidDataYet;
                return;
            }
            double lat = _mainPageViewModel.BuildingSearch.Latitude!.Value;
            double lon = _mainPageViewModel.BuildingSearch.Longitude!.Value;
            await _mainPageViewModel.Transit.SearchTransitAsync(lat, lon, _transitSearchRange);
        }

        private void OnGetCachedLocationsClicked(object sender, EventArgs e)
        {
            LoadCachedLocationsAsync().SafeFireAndForget("OnGetCachedLocationsClicked|LoadCachedLocationsAsync");
        }

        private async Task LoadCachedLocationsAsync()
        {
            await _mainPageViewModel.BuildingSearch.GetGpsAsync();
            // Make sure we have user location for distance calculation
            if (!_mainPageViewModel.BuildingSearch.HasValidGPS)
            {
                _mainPageViewModel.BuildingSearch.Status = Localisation.GpsNoValidDataYet;
                return;
            }

            double userLat = _mainPageViewModel.BuildingSearch.Latitude!.Value;
            double userLon = _mainPageViewModel.BuildingSearch.Longitude!.Value;
            int overrideMeters = UserSettings.Instance.CacheRangeOverrideMeters;
            int range = overrideMeters > 0
                ? overrideMeters
                : _mainPageViewModel.BuildingSearch.Range;

            // Load cached locations from SQLite and filter to the selected range
            var cachedLocations = await App.LocationCacheDb.GetAllAsync(userLat, userLon);
            var filtered = cachedLocations.Where(loc => loc.Distance <= range).ToHashSet();

            // Update the LocationStore
            LocationStore.Instance.SetBuildingLocations(filtered);

            // Refresh UI list
            _mainPageViewModel.BuildingSearch.RefreshBuildings();            
        }

        private void OnGetCachedTransitLocationsClicked(object sender, EventArgs e)
        {
            LoadCachedTransitLocationsAsync().SafeFireAndForget("OnGetCachedTransitLocationsClicked");
        }

        private async Task LoadCachedTransitLocationsAsync()
        {
            await _mainPageViewModel.BuildingSearch.GetGpsAsync();
            if (!_mainPageViewModel.BuildingSearch.HasValidGPS)
            {
                _mainPageViewModel.Transit.Status = Localisation.GpsNoValidDataYet;
                return;
            }

            double userLat = _mainPageViewModel.BuildingSearch.Latitude!.Value;
            double userLon = _mainPageViewModel.BuildingSearch.Longitude!.Value;
            int overrideMeters = UserSettings.Instance.CacheRangeOverrideMeters;
            int range = overrideMeters > 0 ? overrideMeters : _transitSearchRange;

            var stations = await App.TransitStationCacheDb.GetAllAsync(userLat, userLon);
            var filteredStations = stations.Where(s => s.Distance <= range).ToHashSet();

            var routes = await App.TransitLineCacheDb.GetAllAsync(userLat, userLon, range);

            _mainPageViewModel.Transit.SetSearchCoordinates(userLat, userLon);
            LocationStore.Instance.SetTransportStartLocations(filteredStations);
            LocationStore.Instance.SetTransitLines(routes);

            _mainPageViewModel.Transit.RefreshStations();
            _mainPageViewModel.Transit.RefreshRoutes(preserveSelection: false);
            _mainPageViewModel.Transit.Status = $"Loaded {filteredStations.Count} stops, {routes.Count} routes from cache.";
        }

        private bool _manualResumeInProgress = false;

        private async void OnManualResumeClicked(object sender, EventArgs e)
        {
            if (_manualResumeInProgress) return;
            _manualResumeInProgress = true;

            try
            {
                var recoveryService = RecoveryManager.Instance;
                var snapshot = recoveryService.LoadSnapshot();
                if (snapshot == null) return;

                // Use current selected sensor
                var selectedDevice = _mainPageViewModel.Sensor.SelectedDevice;
                if (selectedDevice == null)
                {
                    await DisplayAlertAsync(Localisation.DialogNoSensorTitle, Localisation.DialogNoSensorMessage, "OK");
                    return;
                }

                await _mainPageViewModel.Sensor.SelectDeviceAsync(selectedDevice);

                // Abort if the sensor didn't actually connect — avoids starting a recording
                // loop with a null provider which would crash on the first RefreshHistoryAsync.
                if (CO2Monitors.CO2MonitorManager.Instance.ActiveCO2MonitorProvider == null)
                {
                    await DisplayAlertAsync(Localisation.DialogSensorNotReadyTitle, Localisation.DialogSensorNotReadyMessage, "OK");
                    return;
                }

                await RecordingManager.Instance.TryRecoverRecordingAfterDeviceReadyAsync(snapshot, selectedDevice.Id.ToString(), forceDeviceId: true);

                ManualResumeButton.IsVisible = false;

                await NavigateAsync(snapshot.IsTransitRecording ? "///transit" : "///building");
            }
            finally
            {
                _manualResumeInProgress = false;
            }
        }

        private void StartCo2TimerOnce()
        {
            if (_co2liveValueUpdateTimer != null)
                return;

            _co2liveValueUpdateTimer = Dispatcher.CreateTimer();
            _co2liveValueUpdateTimer.Interval = TimeSpan.FromSeconds(15);
            _co2liveValueUpdateTimer.Tick += OnCo2TimerTick;
            _co2liveValueUpdateTimer.Start();
        }

        private async void OnCo2TimerTick(object? sender, EventArgs e)
        {
            
            if (!pageActive) return;
            Logger.WriteToLog("OnCo2TimerTick Called && is after active page check return");
            var sensorVm = _mainPageViewModel.Sensor;
            if (sensorVm.SelectedDevice == null)
                return;

            try
            {
                if (!sensorVm.IsDeviceConnected)
                {
                    // Provider dropped (e.g. GATT error 133) — reconnect the same device.
                    Logger.WriteToLog("OnCo2TimerTick: provider gone, reconnecting...");
                    await sensorVm.SelectDeviceAsync(sensorVm.SelectedDevice);
                    return;
                }
                await sensorVm.RefreshLiveCO2Async();
            }
            catch (Exception ex)
            {
                Logger.WriteToLog($"CO₂ Live update failed: {ex}", minimumLogMode: Enumerations.LogMode.Default);
            }
        }

        private void OnOpenUrlClicked(object sender, EventArgs e)
        {
            if (sender is Button btn && btn.CommandParameter is string url)
                Launcher.OpenAsync(new Uri(url)).SafeFireAndForget("OnOpenUrlClicked");
        }

        private void OnOpenManualClicked(object sender, EventArgs e)
        {
            // Translated manuals exist only for these; any other app language (e.g. Spanish)
            // gets the English one rather than a 404.
            string[] manualLanguages = ["de", "fr", "pt"];
            string lang = UserSettings.Instance.Language?.ToLowerInvariant() ?? "";
            string url = manualLanguages.Contains(lang)
                ? $"https://indoorco2map.com/manual2_{lang}.pdf"
                : "https://indoorco2map.com/manual2.pdf";
            Launcher.OpenAsync(new Uri(url)).SafeFireAndForget("OnOpenManualClicked");
        }

    }
}
