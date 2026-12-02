using HydroExplorer.Utils;

namespace HydroExplorer.Helpers
{
    internal class EventBus
    {
        // One line per important app event, Debug builds only (Output window).
        [System.Diagnostics.Conditional("DEBUG")]
        private static void Log(string message) =>
            System.Diagnostics.Debug.WriteLine($"[Event] {message}");

        // A project/plan switch can publish the same plan or profile from two places a few
        // ms apart. Identical back-to-back values are dropped so every subscriber (map
        // layers, plots, line lists) does its work once.
        private static readonly Dictionary<string, (string Value, DateTime At)> _last = [];
        private static readonly TimeSpan _dupWindow = TimeSpan.FromSeconds(1);

        private static bool IsDuplicate(string eventName, string value)
        {
            lock (_last)
            {
                var now = DateTime.UtcNow;
                if (_last.TryGetValue(eventName, out var prev) && prev.Value == value && now - prev.At < _dupWindow)
                    return true;
                _last[eventName] = (value, now);
                return false;
            }
        }

        private static string Name(string? path) =>
            string.IsNullOrEmpty(path) ? "(none)" : System.IO.Path.GetFileName(path.TrimEnd('\\', '/'));

        public static event Action<string>? HdfPathASelected;
        public static event Action<string>? HdfPathBSelected;
        public static void PublishHdfPathA(string path) => HdfPathASelected?.Invoke(path);
        public static void PublishHdfPathB(string path) => HdfPathBSelected?.Invoke(path);

        public static event Action<string[], string>? HdfFileASelected;
        public static void PublishHdfFileA(string[] profiles, string planNameA)
            => HdfFileASelected?.Invoke(profiles, planNameA);

        public static event Action<string[], string>? HdfFileBSelected;
        public static void PublishHdfFileB(string[] profiles, string planNameB)
            => HdfFileBSelected?.Invoke(profiles, planNameB);

        public static event Action<string>? ProjPathSelected;
        public static void PublishProjPath(string path)
        {
            Log($"Project selected: {path}");
            ProjPathSelected?.Invoke(path);
        }

        public static void PublishProjPathChanged(string projPath)
        {
            Log($"Project changed: {projPath}");
            ProjPathChanged?.Invoke(projPath);
        }

        public static void PublishRunPath(string path)
        {
            Log($"HMS run selected: {Name(path)}");
            RunPathSelected?.Invoke(path);
        }

        public static event Action<string>? ProjPathChanged;



        public static event Action<string>? RunPathSelected;

        public static event Action<string>? HmsPathChanged;
        public static void PublishHmsPathChanged(string path)
        {
            Log($"HMS project changed: {Name(path)}");
            HmsPathChanged?.Invoke(path);
        }

        // Carries the current resolved HDF paths directly. Use "" (not null) for
        // "no plan selected" (e.g. Plan B = "None") so subscribers can't mistake
        // "no override" for "explicitly cleared". Subscribers should treat this
        // payload as authoritative and NOT re-read hdfPathA/hdfPathB from
        // UserSettings — the settings file write is debounced (~300ms) and a
        // disk re-read here can race ahead of it and pick up stale paths.
        public static event Action<string, string>? HdfPathChanged;
        public static void PublishHdfPathChanged(string hdfPathA, string hdfPathB)
        {
            if (IsDuplicate(nameof(HdfPathChanged), hdfPathA + "|" + hdfPathB)) return;
            Log($"Plans changed: A={Name(hdfPathA)} B={Name(hdfPathB)}");
            HdfPathChanged?.Invoke(hdfPathA, hdfPathB);
        }

        public static event Action<string>? ProfileChanged;
        public static void PublishProfileChanged(string profileName)
        {
            if (IsDuplicate(nameof(ProfileChanged), profileName)) return;
            Log($"Profile changed: {profileName}");
            ProfileChanged?.Invoke(profileName);
        }


        public static event Action<string, string, string, string>? GeometryPathsResolved;
        public static void PublishGeometryPathsResolved(string pathSubBasins, string pathXS, string pathRiver, string pathBNDY)
        {
            Log($"Geometry paths: XS={Name(pathXS)} River={Name(pathRiver)} BNDY={Name(pathBNDY)} SubBasins={Name(pathSubBasins)}");
            GeometryPathsResolved?.Invoke(pathSubBasins, pathXS, pathRiver, pathBNDY);
        }



        // True when the user Shift-clicked a project in the Projects list: rebuild the
        // map even if that project is already open (a manual full refresh).
        public static bool ForceMapRebuild { get; set; }

        // Ask the top tab control to show the tab with this header (e.g. "1D RAS").
        public static event Action<string>? TopTabRequested;
        public static void RequestTopTab(string tabHeader) => TopTabRequested?.Invoke(tabHeader);

        public static event Action<string>? TopTabChanged;
        public static void RaiseTopTabChanged(string tabHeader)
        {
            Log($"Top tab: {tabHeader}");
            TopTabChanged?.Invoke(tabHeader);
        }


        public static event Action<string>? ShpPathSelected;
        public static void PublishShpPath(string path) => ShpPathSelected?.Invoke(path);


        public static event Action<UserSettings>? AppLoaded;
        public static void PublishAppLoaded(UserSettings settings) => AppLoaded?.Invoke(settings);



        public static event Action<string, string>? DssRunSelected;
        public static void PublishDssRunSelected(string dssPath, string runName)
            => DssRunSelected?.Invoke(dssPath, runName);

        public static event Action<string, string>? DssRunBSelected;
        public static void PublishDssRunBSelected(string dssPath, string runName)
            => DssRunBSelected?.Invoke(dssPath, runName);




        public static event Action<string, string>? PlanNamesChanged;
        public static void PublishPlanNamesChanged(string planA, string planB)
        {
            if (IsDuplicate(nameof(PlanNamesChanged), planA + "|" + planB)) return;
            Log($"Plan names: A={planA} B={planB}");
            PlanNamesChanged?.Invoke(planA, planB);
        }


        public static event Action<string>? RecentProjectSelected;
        public static void PublishRecentProjectSelected(string projPath)
        {
            Log($"Recent project selected: {projPath}");
            RecentProjectSelected?.Invoke(projPath);
        }


        public static event Action? MapOverViewReady;
        public static void PublishMapOverViewReady() => MapOverViewReady?.Invoke();


        public static event Action<GageResult>? GageDataReady;
        public static void PublishGageDataReady(GageResult result) => GageDataReady?.Invoke(result);



        public static event Action<string>? ProfileMismatchWarning;
        public static void PublishProfileMismatchWarning(string message) => ProfileMismatchWarning?.Invoke(message);

        public static event Action<double, double, double, double>? OmegaInputChanged;
        public static void PublishOmegaInputChanged(double area, double slope, double precip, double omega)
            => OmegaInputChanged?.Invoke(area, slope, precip, omega);

        // Fires whenever the resolved model dimensionality (1D/2D/Mixed/Unknown)
        // for the currently-selected Plan A changes, so views that only make
        // sense for one dimensionality (1D RAS = 1D, 2D map layer = 2D)
        // can guard themselves without recomputing it independently.
        public static event Action<ModelDimensions>? ModelDimensionsChanged;
        public static void PublishModelDimensionsChanged(ModelDimensions dims)
        {
            CurrentModelDimensions = dims;
            if (IsDuplicate(nameof(ModelDimensionsChanged), dims.ToString())) return;
            Log($"Model type: {dims}");
            ModelDimensionsChanged?.Invoke(dims);
        }

        // Latest published value, for views created after the event already fired.
        public static ModelDimensions CurrentModelDimensions { get; private set; } = ModelDimensions.Unknown;

        // Fires after the user picks a different projects folder, so every project tree
        // (HEC-RAS, HEC-HMS, geometry) can rebuild itself against the new root.
        // Fires when the user picks (or clears, with "") the project's user geometry overlay.
        public static event Action<string>? UserGeometryChanged;
        public static void PublishUserGeometryChanged(string path)
        {
            Log($"User geometry: {(string.IsNullOrEmpty(path) ? "(cleared)" : path)}");
            UserGeometryChanged?.Invoke(path);
        }

        public static event Action<string>? ProjectsRootChanged;
        public static void PublishProjectsRootChanged(string path)
        {
            Log($"Projects root: {path}");
            ProjectsRootChanged?.Invoke(path);
        }

    }
}