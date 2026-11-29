using Mapsui;
using System.Globalization;

namespace HydroExplorer.Helpers
{
    public class MapStateService
    {
        public event Action<ProjectPaths>? PathsReady;
        public ProjectPaths? CurrentPaths { get; private set; }

        public string? CurrentXsPath { get; set; }

        /// <summary>
        /// River stations whose cross sections intersect the current map view, or
        /// null when there is nothing to filter by (no XS layer yet). The table
        /// uses this to list only what is visible on the map.
        /// </summary>
        public HashSet<string>? VisibleStations { get; private set; }

        /// <summary>
        /// Every station that has a cross section on the map (same keys as
        /// <see cref="VisibleStations"/>). Lets the table tell "nothing on screen"
        /// apart from "the shapefile and the table don't use comparable station
        /// labels", in which case it must not filter.
        /// </summary>
        public HashSet<string>? KnownStations { get; set; }

        /// <summary>
        /// Canonical key for a river station so the shapefile's value (a number
        /// written to a DBF) and the HDF's string compare equal: ignores spaces, a
        /// trailing '*' (interpolated section) and trailing zeros ("571.0" == "571").
        /// </summary>
        public static string StationKey(string? station)
        {
            if (string.IsNullOrWhiteSpace(station)) return string.Empty;

            var t = station.Trim().TrimEnd('*').Trim();
            if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ||
                double.TryParse(t, NumberStyles.Float, CultureInfo.CurrentCulture, out v))
                return Math.Round(v, 3).ToString("0.###", CultureInfo.InvariantCulture);

            return t.ToUpperInvariant();
        }
        public event Action? VisibleStationsChanged;

        public void PublishVisibleStations(HashSet<string>? stations)
        {
            if (stations == null ? VisibleStations == null
                                 : VisibleStations != null && VisibleStations.SetEquals(stations))
                return;

            VisibleStations = stations;
            VisibleStationsChanged?.Invoke();
        }

        public void Publish(ProjectPaths paths)
        {
            CurrentPaths = paths;
            PathsReady?.Invoke(paths);
        }
    }

    public record ProjectPaths(
        string ProjPath,
        string PathXS,
        string PathRiver,
        string PathBNDY,
        string PathHdfA,
        string PathHdfB,
        string PathHMS,
        string PathSubBasins
    );
}