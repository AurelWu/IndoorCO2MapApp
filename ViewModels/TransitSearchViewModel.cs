using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IndoorCO2MapAppV2.DebugTools;
using IndoorCO2MapAppV2.ExtensionMethods;
using IndoorCO2MapAppV2.PersistentData;
using IndoorCO2MapAppV2.Resources.Strings;
using IndoorCO2MapAppV2.Spatial;
using IndoorCO2MapAppV2.UIUtility;
using System.Collections.ObjectModel;
using System.Windows.Input;

namespace IndoorCO2MapAppV2.ViewModels
{
    public partial class TransitSearchViewModel : ObservableObject
    {
        private readonly LocationStore _locationStore = LocationStore.Instance;

        private double _searchLat;
        private double _searchLon;

        public List<string> ModeFilterOptions { get; }

        public ObservableCollection<LocationData> Stations { get; } = [];
        public ObservableCollection<TransitLineData> FilteredRoutes { get; } = [];

        // Flights have no OSM route: the user picks the departure airport from the bundled
        // list and types the flight number instead of choosing a route.
        public ObservableCollection<LocationData> Airports { get; } = [];

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanStartRecording))]
        private LocationData? selectedAirport;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanStartRecording))]
        [NotifyPropertyChangedFor(nameof(ParsedFlight))]
        [NotifyPropertyChangedFor(nameof(ShowFlightNumberHint))]
        private string flightNumberText = "";

        public FlightNumber? ParsedFlight => FlightNumber.TryParse(FlightNumberText, out var f) ? f : null;

        public bool ShowFlightNumberHint => !string.IsNullOrWhiteSpace(FlightNumberText) && ParsedFlight == null;

        public bool IsFlightMode => ModeFilter == Localisation.TransitModePlane;
        public bool IsRouteMode => !IsFlightMode;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanStartRecording))]
        private LocationData? selectedStation;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanStartRecording))]
        private TransitLineData? selectedRoute;

        [ObservableProperty]
        private string routeFilterText = "";

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsFlightMode))]
        [NotifyPropertyChangedFor(nameof(IsRouteMode))]
        [NotifyPropertyChangedFor(nameof(CanStartRecording))]
        [NotifyPropertyChangedFor(nameof(SearchButtonText))]
        private string modeFilter = Localisation.TransitModeAll;

        [ObservableProperty]
        private string status = "";

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(SearchButtonText))]
        private bool isSearching;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasRouteGeometry))]
        private RouteGeometry? selectedRouteGeometry;

        [ObservableProperty]
        private bool isLoadingRouteGeometry;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(RoutePreviewExpanderText))]
        private bool isRoutePreviewExpanded = true;

        // Refreshed from UserSettings on MainPage.OnAppearing so the binding updates
        // when the user toggles the setting and navigates back.
        private bool _showRoutePreview = PersistentData.UserSettings.Instance.ShowRoutePreview;
        public bool ShowRoutePreview
        {
            get => _showRoutePreview;
            set
            {
                if (_showRoutePreview == value) return;
                _showRoutePreview = value;
                OnPropertyChanged();
                if (!value) SelectedRouteGeometry = null;
            }
        }

        public bool HasRouteGeometry => SelectedRouteGeometry != null;
        public string RoutePreviewExpanderText => IsRoutePreviewExpanded ? "▲" : "▼";

        public string SearchButtonText =>
            IsSearching ? Localisation.TransitSearchingButton
            : IsFlightMode ? Localisation.TransitSearchAirports
            : Localisation.TransitSearchButton;

        public bool CanStartRecording => IsFlightMode
            ? SelectedAirport != null && ParsedFlight != null
            : SelectedStation != null && SelectedRoute != null;

        public bool IsStationFavourited =>
            SelectedStation != null &&
            UserSettings.Instance.FavouriteLocationKeys.Contains(SelectedStation.FavouriteKey);

        public Color StationStarColor => IsStationFavourited ? Color.FromArgb("#512BD4") : Color.FromArgb("#BDBDBD");

        public bool IsRouteFavourited
        {
            get
            {
                if (SelectedRoute == null) return false;
                double rLat = Math.Round(_searchLat, 2);
                double rLon = Math.Round(_searchLon, 2);
                return UserSettings.Instance.FavouriteTransitRoutes
                    .Any(f => f.RouteId == SelectedRoute.ID && f.Lat == rLat && f.Lon == rLon);
            }
        }

        public Color RouteStarColor => IsRouteFavourited ? Color.FromArgb("#512BD4") : Color.FromArgb("#BDBDBD");

        public ICommand ToggleStationFavouriteCommand => new Command(() =>
        {
            if (SelectedStation == null) return;
            var key = SelectedStation.FavouriteKey;
            var keys = new List<string>(UserSettings.Instance.FavouriteLocationKeys);
            if (!keys.Remove(key)) keys.Add(key);
            UserSettings.Instance.FavouriteLocationKeys = keys;
            OnPropertyChanged(nameof(IsStationFavourited));
            OnPropertyChanged(nameof(StationStarColor));
            RefreshStations();
        });

        public ICommand ToggleRouteFavouriteCommand => new Command(() =>
        {
            if (SelectedRoute == null) return;
            double rLat = Math.Round(_searchLat, 2);
            double rLon = Math.Round(_searchLon, 2);
            var favs = new List<TransitRouteFavourite>(UserSettings.Instance.FavouriteTransitRoutes);
            var existing = favs.FirstOrDefault(f => f.RouteId == SelectedRoute.ID && f.Lat == rLat && f.Lon == rLon);
            if (existing != null) favs.Remove(existing);
            else favs.Add(new TransitRouteFavourite { RouteId = SelectedRoute.ID, Lat = rLat, Lon = rLon });
            UserSettings.Instance.FavouriteTransitRoutes = favs;
            OnPropertyChanged(nameof(IsRouteFavourited));
            OnPropertyChanged(nameof(RouteStarColor));
            RefreshRoutes(preserveSelection: true);
        });

        public IRelayCommand<string> ModeFilterChangedCommand { get; }

        /// <param name="includeFlights">False for changing the route during a recording: a bus
        /// ride can't turn into a flight.</param>
        public TransitSearchViewModel(bool includeFlights = true)
        {
            // Light rail and monorail are filed under Train (see RefreshRoutes): in OSM the
            // S-Bahn is usually route=light_rail, and the space went to Plane.
            ModeFilterOptions = [Localisation.TransitModeAll, Localisation.TransitModeBus, Localisation.TransitModeTram,
                                 Localisation.TransitModeTrain, Localisation.TransitModeSubway];
            if (includeFlights)
                ModeFilterOptions.Add(Localisation.TransitModePlane);

            ModeFilterChangedCommand = new RelayCommand<string>(mode =>
            {
                if (mode == null) return;
                ModeFilter = mode;
                RefreshRoutes(preserveSelection: false);
            });
        }

        [RelayCommand]
        private void ToggleRoutePreviewExpanded() => IsRoutePreviewExpanded = !IsRoutePreviewExpanded;

        partial void OnRouteFilterTextChanged(string value) => RefreshRoutes(preserveSelection: true);

        partial void OnSelectedStationChanged(LocationData? value)
        {
            OnPropertyChanged(nameof(IsStationFavourited));
            OnPropertyChanged(nameof(StationStarColor));
        }

        partial void OnSelectedRouteChanged(TransitLineData? value)
        {
            OnPropertyChanged(nameof(IsRouteFavourited));
            OnPropertyChanged(nameof(RouteStarColor));
            SelectedRouteGeometry = null;
            if (value == null || !ShowRoutePreview || UserSettings.Instance.UseLiveLocationService) return;
            IsRoutePreviewExpanded = true;
            LoadRouteGeometryAsync(value.ID).SafeFireAndForget("TransitSearchViewModel|LoadRouteGeometry");
        }

        private async Task LoadRouteGeometryAsync(long routeId)
        {
            IsLoadingRouteGeometry = true;
            try { SelectedRouteGeometry = await RT01RouteService.Instance.FetchRouteGeometryAsync(routeId); }
            catch (Exception ex) { Logger.WriteToLog($"TransitSearchViewModel|LoadRouteGeometryAsync: {ex.Message}"); }
            finally { IsLoadingRouteGeometry = false; }
        }

        public void SetSearchCoordinates(double lat, double lon)
        {
            _searchLat = lat;
            _searchLon = lon;
            TransitRouteDisplayConverter.CurrentSearchLat = lat;
            TransitRouteDisplayConverter.CurrentSearchLon = lon;
        }

        /// <summary>
        /// Shown under the airport picker: "no airports within 5 km" or a GPS problem. Separate
        /// from <see cref="Status"/>, which the main page doesn't display.
        /// </summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasAirportStatus))]
        private string airportStatus = "";

        public bool HasAirportStatus => !string.IsNullOrEmpty(AirportStatus);

        /// <summary>Fills <see cref="Airports"/> from the bundled list: no network needed.</summary>
        public async Task LoadAirportsAsync(double lat, double lon)
        {
            IsSearching = true;
            AirportStatus = "";
            try
            {
                await AirportDirectory.EnsureLoadedAsync();
                var favKeys = UserSettings.Instance.FavouriteLocationKeys;
                // ~4,000 distance checks: off the UI thread.
                var list = await Task.Run(() => AirportDirectory.FindNear(lat, lon));

                Airports.Clear();
                foreach (var a in list.Where(a => favKeys.Contains(a.FavouriteKey))
                                      .Concat(list.Where(a => !favKeys.Contains(a.FavouriteKey))))
                    Airports.Add(a);

                SelectedAirport = Airports.FirstOrDefault();
                AirportStatus = Airports.Count == 0 ? Localisation.TransitNoAirportsNearby : "";
            }
            catch (Exception ex)
            {
                Logger.WriteToLog($"TransitSearchViewModel|LoadAirportsAsync failed: {ex.Message}");
                AirportStatus = Localisation.TransitSearchFailed;
            }
            finally
            {
                IsSearching = false;
            }
        }

        public async Task SearchTransitAsync(double lat, double lon, int searchRange, CancellationToken ct = default)
        {
            if (IsFlightMode)
            {
                await LoadAirportsAsync(lat, lon);
                return;
            }

            IsSearching = true;
            Status = "Searching transit…";
            try
            {
                List<LocationData> stations;
                List<TransitLineData> routes;

                if (UserSettings.Instance.UseLiveLocationService)
                {
                    (stations, routes) = await SearchTransitOverpassAsync(lat, lon, searchRange, ct);
                }
                else
                {
                    var result = await PMTilesTransitService.Instance.SearchAsync(lat, lon, searchRange, ct);
                    stations = result.stations;
                    routes = result.routes;
                }

                SetSearchCoordinates(lat, lon);

                _locationStore.SetTransportStartLocations(stations);
                _locationStore.SetTransitLines(routes);

                RefreshStations();
                RefreshRoutes(preserveSelection: false);

                if (UserSettings.Instance.EnableLocationCaching)
                {
                    foreach (var s in stations)
                        await App.TransitStationCacheDb.InsertOrReplaceAsync(s);
                    foreach (var r in routes)
                        await App.TransitLineCacheDb.InsertOrReplaceAsync(r, lat, lon);
                    await App.TransitStationCacheDb.TrimAsync(100_000);
                    await App.TransitLineCacheDb.TrimAsync(100_000);
                }

                Status = $"Found {stations.Count} stops, {routes.Count} routes.";
                Logger.WriteToLog($"TransitSearchViewModel|SearchTransitAsync: {stations.Count} stations, {routes.Count} routes");
            }
            catch (OperationCanceledException)
            {
                Status = "Search cancelled.";
            }
            catch (Exception ex)
            {
                Logger.WriteToLog($"TransitSearchViewModel|SearchTransitAsync failed: {ex.Message}");
                Status = $"Search failed: {ex.Message}";
            }
            finally
            {
                IsSearching = false;
            }
        }

        private async Task<(List<LocationData> stations, List<TransitLineData> routes)> SearchTransitOverpassAsync(
            double lat, double lon, int searchRange, CancellationToken ct)
        {
            string query = OverpassQueryBuilder.CreateTransportOverpassQuery(lat, lon, searchRange, startLocation: true);
            string? json = await OverpassDataFetcher.Instance.FetchOverpassDataAsync(query, ct);
            if (json == null)
                return ([], []);

            var stations = OverpassDataParser.ParseTransitStopsFromOverpassResponse(json, lat, lon);
            var routes = OverpassDataParser.ParseTransitLinesFromOverpassResponse(json, lat, lon);
            return (stations, routes);
        }

        public void RefreshStations()
        {
            var favKeys = UserSettings.Instance.FavouriteLocationKeys;
            var list = _locationStore.TransportStartLocationData
                .OrderBy(s => s.Distance)
                .ToList();

            var sorted = list.Where(s => favKeys.Contains(s.FavouriteKey))
                             .Concat(list.Where(s => !favKeys.Contains(s.FavouriteKey)));

            Stations.Clear();
            foreach (var s in sorted)
                Stations.Add(s);

            SelectedStation = Stations.FirstOrDefault();
        }

        public void RefreshRoutes(bool preserveSelection)
        {
            var previous = preserveSelection ? SelectedRoute : null;

            string[] osmTypes = [];
            if (ModeFilter == Localisation.TransitModeBus)            osmTypes = ["bus"];
            else if (ModeFilter == Localisation.TransitModeTram)      osmTypes = ["tram"];
            else if (ModeFilter == Localisation.TransitModeTrain)     osmTypes = ["train", "light_rail", "monorail"];
            else if (ModeFilter == Localisation.TransitModeSubway)    osmTypes = ["subway"];

            IEnumerable<TransitLineData> data = _locationStore.TransitLines;

            if (osmTypes.Length > 0)
                data = data.Where(r => osmTypes.Contains(r.VehicleType, StringComparer.OrdinalIgnoreCase));

            var ft = RouteFilterText?.Trim() ?? "";
            if (!string.IsNullOrEmpty(ft))
                data = data.Where(r => r.Name.Contains(ft, StringComparison.OrdinalIgnoreCase));

            data = data.OrderBy(r => r.Name);

            double rLat = Math.Round(_searchLat, 2);
            double rLon = Math.Round(_searchLon, 2);
            var favIds = UserSettings.Instance.FavouriteTransitRoutes
                .Where(f => f.Lat == rLat && f.Lon == rLon)
                .Select(f => f.RouteId)
                .ToHashSet();

            var list = data.ToList();
            var sorted = list.Where(r => favIds.Contains(r.ID))
                             .Concat(list.Where(r => !favIds.Contains(r.ID)));

            FilteredRoutes.Clear();
            foreach (var r in sorted)
                FilteredRoutes.Add(r);

            SelectedRoute = (previous != null && FilteredRoutes.Contains(previous))
                ? previous
                : FilteredRoutes.FirstOrDefault();
        }
    }
}
