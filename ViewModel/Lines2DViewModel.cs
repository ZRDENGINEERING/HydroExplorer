using HydroExplorer.Helpers;
using HydroExplorer.Utils;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;

namespace HydroExplorer.ViewModel
{
    /// <summary>
    /// Shared state for the 2D RAS tab: the profile lines and reference lines of the
    /// open plan (with their check boxes), plus the cached 2D results the plots use.
    /// One instance feeds the line tables, the map layer and the bottom plots, so a
    /// check box toggled anywhere is reflected everywhere.
    /// </summary>
    public class Lines2DViewModel
    {
        public ObservableCollection<Line2DItem> ProfileLines { get; } = [];
        public ObservableCollection<Line2DItem> ReferenceLines { get; } = [];

        public string? PlanHdfPath { get; private set; }
        public string? GeomHdfPath { get; private set; }

        /// <summary>Max-WSE/terrain cells from the 2D reader (shared with the map layer).</summary>
        public IReadOnlyList<HecRas2DCell>? Cells { get; private set; }

        /// <summary>Reference-line hydrographs, keyed by line name (unsteady plans).</summary>
        public Dictionary<string, RefLineSeries> ReferenceSeries { get; private set; } = [];

        public bool HasLines => ProfileLines.Count > 0 || ReferenceLines.Count > 0;

        public IEnumerable<Line2DItem> CheckedLines =>
            ProfileLines.Concat(ReferenceLines).Where(l => l.IsChecked);

        /// <summary>The line lists were rebuilt (new plan/project).</summary>
        public event Action? LinesLoaded;
        /// <summary>A line was checked/unchecked.</summary>
        public event Action? SelectionChanged;
        /// <summary>Cells or reference series were refreshed for the same lines.</summary>
        public event Action? ResultsUpdated;

        public Lines2DViewModel()
        {
            EventBus.HdfPathChanged += (hdfPathA, _) =>
                Application.Current.Dispatcher.Invoke(() => Load(hdfPathA));
        }

        private void Load(string? planHdfPath)
        {
            try
            {
                var previouslyChecked = ProfileLines.Concat(ReferenceLines)
                    .Where(l => l.IsChecked).Select(l => l.Key).ToHashSet();

                foreach (var l in ProfileLines.Concat(ReferenceLines).ToList())
                    l.PropertyChanged -= OnLineChanged;
                ProfileLines.Clear();
                ReferenceLines.Clear();
                Cells = null;
                ReferenceSeries = [];
                PlanHdfPath = planHdfPath;
                GeomHdfPath = null;

                if (!string.IsNullOrEmpty(planHdfPath) && File.Exists(planHdfPath))
                {
                    GeomHdfPath = HecRasPrjReader.ResolveGeomHdf(planHdfPath);
                    bool has2D;
                    if (ModelDimensionsStore.TryGetKnown(planHdfPath, out var knownDims) && knownDims != ModelDimensions.Unknown)
                        has2D = knownDims == ModelDimensions.TwoDOnly || knownDims == ModelDimensions.Mixed;
                    else
                        has2D = GeomHdfPath != null && HecRasHdfReader.GetModelDimensions(GeomHdfPath).Item2;

                    if (has2D)
                    {
                        var lines = HecRas2DLinesReader.ReadLines(GeomHdfPath);
                        if (!lines.Any(l => l.Kind == Line2DKind.Profile))
                        {
                            // Not in the HDF - look for profile-line shapefiles in the project folder.
                            string? projDir = Path.GetDirectoryName(planHdfPath);
                            lines.AddRange(HecRas2DLinesReader.ReadProfileShapefiles(
                                projDir, () => GeomHdfPath == null ? null : HecRas2DHdfReader.TryReadProjectionWkt(GeomHdfPath)));
                        }
                        foreach (var l in lines.Where(l => l.Kind == Line2DKind.Profile)) ProfileLines.Add(l);
                        foreach (var l in lines.Where(l => l.Kind == Line2DKind.Reference)) ReferenceLines.Add(l);
                        ReferenceSeries = HecRas2DLinesReader.ReadReferenceSeries(planHdfPath);

                        // Keep the user's checks across plan changes in the same project;
                        // otherwise start with the first line of each kind checked.
                        foreach (var l in lines) l.IsChecked = previouslyChecked.Contains(l.Key);
                        if (!lines.Any(l => l.IsChecked))
                        {
                            if (ProfileLines.Count > 0) ProfileLines[0].IsChecked = true;
                            if (ReferenceLines.Count > 0) ReferenceLines[0].IsChecked = true;
                        }
                        foreach (var l in lines) l.PropertyChanged += OnLineChanged;
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Lines2DViewModel.Load failed: {ex.Message}");
            }

            LinesLoaded?.Invoke();
        }

        /// <summary>
        /// Called by the map after it (re)reads the plan's 2D cells, so the profile
        /// plot can sample them without a second pass over the HDF. Also refreshes
        /// the reference hydrographs, since a recomputed plan changes both.
        /// </summary>
        public void SetCells(IReadOnlyList<HecRas2DCell> cells, string? planHdfPath)
        {
            if (!string.Equals(planHdfPath, PlanHdfPath, StringComparison.OrdinalIgnoreCase)) return;
            Cells = cells;
            if (ReferenceLines.Count > 0)
                ReferenceSeries = HecRas2DLinesReader.ReadReferenceSeries(planHdfPath);
            ResultsUpdated?.Invoke();
        }

        private void OnLineChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
            => SelectionChanged?.Invoke();
    }
}
