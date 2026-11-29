using HydroExplorer.Helpers;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace HydroExplorer.ViewModel
{
    /// <summary>Where a selection change came from, so each view knows whether to move the map.</summary>
    public enum SelectionSource { None, Map, Table }

    public class SelectionViewModel : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        private string? _projPath;

        public SelectionViewModel()
        {
            // A selection belongs to one project's cross sections: switching to a
            // different project clears it (re-selecting the open one keeps it).
            EventBus.ProjPathChanged += path =>
            {
                // Unknown previous project (selection made before any switch) counts as changed.
                bool changed = _projPath == null ||
                    !string.Equals(_projPath, path, StringComparison.OrdinalIgnoreCase);
                _projPath = path;
                if (changed && _selectedStations.Count > 0)
                    SetSelection([], null, 0, SelectionSource.None);
            };
        }

        private List<string> _selectedStations = [];

        /// <summary>All selected river stations, in the table's spelling (Ctrl+click adds).</summary>
        public IReadOnlyList<string> SelectedStations => _selectedStations;

        public SelectionSource Source { get; private set; } = SelectionSource.None;

        /// <summary>
        /// Replaces the whole selection. Views listen for <c>SelectedStations</c>.
        /// <paramref name="primary"/> is the most recently picked station.
        /// </summary>
        public void SetSelection(IEnumerable<string?> stations, string? primary, double primaryDelta, SelectionSource source)
        {
            var list = new List<string>();
            var keys = new HashSet<string>();
            foreach (var s in stations)
                if (!string.IsNullOrWhiteSpace(s) && keys.Add(MapStateService.StationKey(s)))
                    list.Add(s!);

            _selectedStations = list;
            Source = source;
            _selectedDelta = primaryDelta;
            _selectedRiverSta = list.Count == 0 ? null
                : !string.IsNullOrWhiteSpace(primary) && keys.Contains(MapStateService.StationKey(primary)) ? primary
                : list[^1];

            OnPropertyChanged(nameof(SelectedStations));
            OnPropertyChanged(nameof(SelectedRiverSta));
            OnPropertyChanged(nameof(SelectedDelta));
        }

        private string? _selectedRiverSta;

        /// <summary>The most recently picked station (null when nothing is selected).</summary>
        public string? SelectedRiverSta
        {
            get => _selectedRiverSta;
            set => SetSelection(string.IsNullOrWhiteSpace(value) ? Array.Empty<string?>() : new[] { value }, value, _selectedDelta, SelectionSource.None);
        }

        private double _selectedLat;
        public double SelectedLat
        {
            get => _selectedLat;
            set { _selectedLat = value; OnPropertyChanged(); }
        }

        private double _selectedLon;
        public double SelectedLon
        {
            get => _selectedLon;
            set { _selectedLon = value; OnPropertyChanged(); }
        }


        private double _selectedDelta;
        public double SelectedDelta
        {
            get => _selectedDelta;
            set { _selectedDelta = value; OnPropertyChanged(); }
        }








    }
}