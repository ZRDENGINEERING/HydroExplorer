using HydroExplorer.Helpers;
using System.IO;

namespace HydroExplorer.Utils
{
    /// <summary>
    /// Remembers whether a project's model is 1D, 2D or mixed in the project's own
    /// settings JSON (ProjectSettings.ModelKind, keyed to the plan it was read from),
    /// so the HDF is opened once to find out and never again for the same plan.
    /// </summary>
    public static class ModelDimensionsStore
    {
        // In-memory copy keyed by project folder, so any reader can ask "is this a 2D
        // model?" without opening an HDF or knowing the current project. Filled
        // whenever a value is read from the JSON or worked out from the HDF.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ModelDimensions> ByFolder = new();

        private static string? FolderKey(string? planPath)
        {
            if (string.IsNullOrEmpty(planPath)) return null;
            try { return Path.GetDirectoryName(Path.GetFullPath(planPath))?.ToLowerInvariant(); }
            catch { return null; }
        }

        public static void Remember(string? planPath, ModelDimensions dims)
        {
            var key = FolderKey(planPath);
            if (key != null && dims != ModelDimensions.Unknown) ByFolder[key] = dims;
        }

        /// <summary>The in-memory value for this plan's project, if known. Never opens a file.</summary>
        public static bool TryGetKnown(string? planPath, out ModelDimensions dims)
        {
            dims = ModelDimensions.Unknown;
            var key = FolderKey(planPath);
            if (key == null) return false;
            if (ByFolder.TryGetValue(key, out dims)) return true;

            // Not in memory yet (first caller after startup): look in the project JSON.
            // Never opens an HDF.
            try
            {
                var repo = Repo;
                if (repo == null || planPath == null) return false;
                var settings = System.Threading.Tasks.Task.Run(() => repo.GetSettings()).GetAwaiter().GetResult();
                string plan = PlanKey(planPath);
                foreach (var kv in settings.Projects)
                {
                    if (!string.Equals(kv.Value.ModelKindPlan, plan, StringComparison.OrdinalIgnoreCase)) continue;
                    string? dir = Path.GetDirectoryName(Path.GetFullPath(kv.Key))?.ToLowerInvariant();
                    if (dir != key) continue;
                    var d = FromText(kv.Value.ModelKind);
                    if (d == ModelDimensions.Unknown) continue;
                    ByFolder[key] = d;
                    dims = d;
                    return true;
                }
            }
            catch { }
            dims = ModelDimensions.Unknown;
            return false;
        }

        /// <summary>Set once at startup so TryGetKnown can read the stored value.</summary>
        public static IUserSettingsRepo? Repo { get; set; }

        /// <summary>True only when this plan's project is already known to be 2D-only. Never opens a file.</summary>
        public static bool IsKnownTwoDOnly(string? planPath)
        {
            var key = FolderKey(planPath);
            return key != null && ByFolder.TryGetValue(key, out var d) && d == ModelDimensions.TwoDOnly;
        }

        /// <summary>The single place that turns "has 1D / has 2D" into a ModelDimensions value.</summary>
        public static ModelDimensions FromFlags(bool has1D, bool has2D) => (has1D, has2D) switch
        {
            (true, true) => ModelDimensions.Mixed,
            (false, true) => ModelDimensions.TwoDOnly,
            (true, false) => ModelDimensions.OneDOnly,
            _ => ModelDimensions.Unknown
        };

        private static string PlanKey(string planPath) => Path.GetFileName(planPath);

        public static string ToText(ModelDimensions dims) => dims switch
        {
            ModelDimensions.OneDOnly => "1D",
            ModelDimensions.TwoDOnly => "2D",
            ModelDimensions.Mixed => "Mixed",
            _ => string.Empty
        };

        private static ModelDimensions FromText(string? text) => text switch
        {
            "1D" => ModelDimensions.OneDOnly,
            "2D" => ModelDimensions.TwoDOnly,
            "Mixed" => ModelDimensions.Mixed,
            _ => ModelDimensions.Unknown
        };

        /// <summary>The stored value for this plan, or false if none (or it was stored for another plan).</summary>
        public static bool TryGet(UserSettings settings, string projKey, string planPath, out ModelDimensions dims)
        {
            dims = ModelDimensions.Unknown;
            if (string.IsNullOrEmpty(projKey) || string.IsNullOrEmpty(planPath)) return false;
            if (!settings.Projects.TryGetValue(projKey, out var proj)) return false;
            if (!string.Equals(proj.ModelKindPlan, PlanKey(planPath), StringComparison.OrdinalIgnoreCase)) return false;

            dims = FromText(proj.ModelKind);
            Remember(planPath, dims);
            return dims != ModelDimensions.Unknown;
        }

        /// <summary>Records a resolved (non-Unknown) value; a failed read is never stored.</summary>
        public static Task SaveAsync(IUserSettingsRepo repo, string projKey, string planPath, ModelDimensions dims)
        {
            if (dims == ModelDimensions.Unknown || string.IsNullOrEmpty(projKey) || string.IsNullOrEmpty(planPath))
                return Task.CompletedTask;

            Remember(planPath, dims);

            return repo.UpdateSettings(s =>
            {
                if (!s.Projects.TryGetValue(projKey, out var proj))
                    proj = s.Projects[projKey] = new ProjectSettings { ProjPath = projKey };

                proj.ModelKind = ToText(dims);
                proj.ModelKindPlan = PlanKey(planPath);
            });
        }

        /// <summary>
        /// Stored value if there is one; otherwise opens the HDF once, stores what it finds, and returns it.
        /// </summary>
        public static async Task<ModelDimensions> GetOrReadAsync(
            IUserSettingsRepo repo, string projKey, string planPath)
        {
            var settings = await repo.GetSettings();
            if (TryGet(settings, projKey, planPath, out var known)) return known;

            // The geometry HDF is the reliable source; the read can come back empty if it
            // collides with another HDF read, so try once more before giving up.
            string target = HecRasPrjReader.ResolveGeomHdf(planPath) ?? planPath;
            var dims = ModelDimensions.Unknown;
            for (int attempt = 0; attempt < 2 && dims == ModelDimensions.Unknown; attempt++)
            {
                var (has1D, has2D) = HecRasHdfReader.GetModelDimensions(target);
                dims = FromFlags(has1D, has2D);
            }
            System.Diagnostics.Debug.WriteLine(
                $"ModelDimensionsStore: '{Path.GetFileName(target)}' -> {dims} (read from HDF, stored in project JSON)");
            await SaveAsync(repo, projKey, planPath, dims);
            return dims;
        }
    }
}
