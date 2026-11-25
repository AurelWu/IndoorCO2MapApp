using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IndoorCO2MapAppV2.CO2Monitors;
using IndoorCO2MapAppV2.ExtensionMethods;
using IndoorCO2MapAppV2.Pages;
using IndoorCO2MapAppV2.Recording;
using IndoorCO2MapAppV2.Resources.Strings;
using IndoorCO2MapAppV2.Spatial;
using System.ComponentModel;

namespace IndoorCO2MapAppV2.ViewModels
{
    public partial class MainPageViewModel : ObservableObject
    {

        public IRelayCommand StartBuildingRecordingCommand { get; }
        public IRelayCommand StartTransitRecordingCommand { get; }
        public IRelayCommand RecordingModeChangedCommand { get; }

        public SensorViewModel Sensor { get; }
        public BuildingSearchViewModel BuildingSearch { get; }
        public TransitSearchViewModel Transit { get; }
        public SettingsViewModel Settings { get; }

        public OverpassFetchState FetchState { get; }

        public List<string> RecordingModeOptions { get; } =
            [Localisation.MainMenuModeBuilding, Localisation.MainMenuModeTransit];

        [ObservableProperty] private bool hasRecordings;
        [ObservableProperty] private bool isTransitMode;

        public bool IsBuildingMode => !IsTransitMode;

        public async Task RefreshHasRecordingsAsync()
        {
            HasRecordings = await App.HistoryDatabase.HasRecordingsAsync();
        }

        public MainPageViewModel()
        {
            StartBuildingRecordingCommand = new AsyncRelayCommand(StartRecordingAsync);
            StartTransitRecordingCommand = new AsyncRelayCommand(StartTransitRecordingAsync);
            RecordingModeChangedCommand = new RelayCommand<string>(mode =>
            {
                IsTransitMode = mode == RecordingModeOptions[1];
                OnPropertyChanged(nameof(IsBuildingMode));
                OnPropertyChanged(nameof(CanStartTransitRecording));
                OnPropertyChanged(nameof(IsTransitRecordingBlocked));
                OnPropertyChanged(nameof(TransitRecordingBlockedReason));
            });

            Sensor = new SensorViewModel();
            BuildingSearch = new BuildingSearchViewModel();
            Transit = new TransitSearchViewModel();
            Settings = SettingsViewModel.Instance;
            FetchState = OverpassDataFetcher.Instance.State;

            _ = RefreshHasRecordingsAsync();

            Sensor.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(Sensor.SelectedDevice) ||
                    e.PropertyName == nameof(Sensor.CurrentCO2) ||
                    e.PropertyName == nameof(Sensor.IsDeviceConnected))
                {
                    OnPropertyChanged(nameof(CanStartBuildingRecording));
                    OnPropertyChanged(nameof(IsStartRecordingBlocked));
                    OnPropertyChanged(nameof(StartRecordingBlockedReason));
                    OnPropertyChanged(nameof(CanStartTransitRecording));
                    OnPropertyChanged(nameof(IsTransitRecordingBlocked));
                    OnPropertyChanged(nameof(TransitRecordingBlockedReason));
                }
            };

            BuildingSearch.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(BuildingSearch.SelectedBuilding))
                {
                    OnPropertyChanged(nameof(CanStartBuildingRecording));
                    OnPropertyChanged(nameof(IsStartRecordingBlocked));
                    OnPropertyChanged(nameof(StartRecordingBlockedReason));
                }
            };

            Transit.PropertyChanged += (s, e) =>
            {
                // CanStartRecording also covers the airport and flight number in Plane mode.
                if (e.PropertyName == nameof(Transit.CanStartRecording))
                {
                    OnPropertyChanged(nameof(CanStartTransitRecording));
                    OnPropertyChanged(nameof(IsTransitRecordingBlocked));
                    OnPropertyChanged(nameof(TransitRecordingBlockedReason));
                }

                // Switching to Plane lists nearby airports straight away when the position is
                // already known; the list is offline, so there's nothing to wait for.
                if (e.PropertyName == nameof(Transit.ModeFilter) && Transit.IsFlightMode &&
                    Transit.Airports.Count == 0 && BuildingSearch.HasValidGPS)
                {
                    Transit.LoadAirportsAsync(BuildingSearch.Latitude!.Value, BuildingSearch.Longitude!.Value)
                        .SafeFireAndForget("MainPageViewModel|LoadAirportsAsync");
                }
            };
        }

        private async Task StartRecordingAsync()
        {
            if (BuildingSearch.SelectedBuilding == null ||
                Sensor.SelectedDevice == null ||
                !Sensor.IsDeviceConnected ||
                Sensor.CurrentCO2 <= 0)
                return;

            var monitorType = Sensor.SelectedDevice.DetectedType
                ?? CO2MonitorProviderFactory.DetectFromName(Sensor.SelectedDevice.Name);

            await RecordingManager.Instance.StartRecordingAsync(
                BuildingSearch.SelectedBuilding.Type,
                BuildingSearch.SelectedBuilding.ID,
                BuildingSearch.SelectedBuilding.Latitude,
                BuildingSearch.SelectedBuilding.Longitude,
                BuildingSearch.SelectedBuilding.Name,
                monitorType?.ToString() ?? "",
                Sensor.SelectedDevice.Id,
                Settings.EnablePreRecording
            );
            await AppPage.NavigateAsync("///building");
        }

        private async Task StartTransitRecordingAsync()
        {
            if (Sensor.SelectedDevice == null || !Sensor.IsDeviceConnected) return;

            // A flight is stored like any transit ride: the airport is the start stop and the
            // flight number the route, with types "a" / "f" and IDs encoded per FlightCodes.
            LocationData start;
            string vehicleType, startType, routeType, routeName, shortRouteName;
            long routeId;
            if (Transit.IsFlightMode)
            {
                if (Transit.SelectedAirport is not { } airport || Transit.ParsedFlight is not { } flight) return;
                start = airport;
                vehicleType = FlightCodes.VehicleType;
                startType = airport.Type;
                routeType = FlightCodes.RouteType;
                routeId = flight.Encoded;
                routeName = shortRouteName = flight.Display;
            }
            else
            {
                if (Transit.SelectedStation is not { } station || Transit.SelectedRoute is not { } route) return;
                start = station;
                vehicleType = route.VehicleType;
                startType = "node";
                routeType = route.NWRType;
                routeId = route.ID;
                routeName = route.Name;
                shortRouteName = route.ShortenedName.Trim();
            }

            var monitorType = Sensor.SelectedDevice.DetectedType
                ?? CO2MonitorProviderFactory.DetectFromName(Sensor.SelectedDevice.Name);

            await RecordingManager.Instance.StartRecordingAsync(
                routeType,
                routeId,
                start.Latitude,
                start.Longitude,
                $"{shortRouteName} ({start.Name})",
                monitorType?.ToString() ?? "",
                Sensor.SelectedDevice.Id,
                Settings.EnablePreRecording);

            var rec = RecordingManager.Instance.ActiveRecording;
            if (rec != null)
            {
                rec.AdditionalDataByParameter.TryAdd("vehicleType", vehicleType);
                rec.AdditionalDataByParameter.TryAdd("startNWRType", startType);
                rec.AdditionalDataByParameter.TryAdd("startID", start.ID.ToString());
                rec.AdditionalDataByParameter.TryAdd("startName", start.Name);
                rec.AdditionalDataByParameter.TryAdd("startLat", start.Latitude.ToString(System.Globalization.CultureInfo.InvariantCulture));
                rec.AdditionalDataByParameter.TryAdd("startLon", start.Longitude.ToString(System.Globalization.CultureInfo.InvariantCulture));
                rec.AdditionalDataByParameter.TryAdd("routeNWRType", routeType);
                rec.AdditionalDataByParameter.TryAdd("routeID", routeId.ToString());
                rec.AdditionalDataByParameter.TryAdd("routeName", routeName);
            }

            await AppPage.NavigateAsync("///transit");
        }

        // A live connection is required, not just a selected sensor: a failed reconnect leaves
        // SelectedDevice set, and starting then produced a recording that never got data.
        public bool CanStartBuildingRecording =>
            BuildingSearch.SelectedBuilding != null &&
            Sensor.SelectedDevice != null &&
            Sensor.IsDeviceConnected &&
            Sensor.CurrentCO2 > 0;

        public bool IsStartRecordingBlocked => !CanStartBuildingRecording;

        public string StartRecordingBlockedReason
        {
            get
            {
                if (BuildingSearch.SelectedBuilding == null) return Localisation.MainMenuBlockedNoBuilding;
                if (Sensor.SelectedDevice == null || !Sensor.IsDeviceConnected)
                                                             return Localisation.MainMenuBlockedNoSensor;
                if (Sensor.CurrentCO2 == 0)                  return Localisation.MainMenuBlockedWaitingCO2;
                return string.Empty;
            }
        }

        public bool CanStartTransitRecording =>
            Transit.CanStartRecording &&
            Sensor.SelectedDevice != null &&
            Sensor.IsDeviceConnected &&
            Sensor.CurrentCO2 > 0;

        public bool IsTransitRecordingBlocked => !CanStartTransitRecording;

        public string TransitRecordingBlockedReason
        {
            get
            {
                if (Transit.IsFlightMode)
                {
                    if (Transit.SelectedAirport == null) return Localisation.MainMenuBlockedNoAirport;
                    if (Transit.ParsedFlight == null)    return Localisation.MainMenuBlockedNoFlightNumber;
                }
                else
                {
                    if (Transit.SelectedStation == null) return Localisation.MainMenuBlockedNoStation;
                    if (Transit.SelectedRoute == null)   return Localisation.MainMenuBlockedNoRoute;
                }
                if (Sensor.SelectedDevice == null || !Sensor.IsDeviceConnected)
                                                     return Localisation.MainMenuBlockedNoSensor;
                if (Sensor.CurrentCO2 == 0)          return Localisation.MainMenuBlockedWaitingCO2;
                return string.Empty;
            }
        }
    }
}
