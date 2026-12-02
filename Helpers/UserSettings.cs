using System.IO;
using System.Text.Json;

namespace HydroExplorer.Helpers
{
    public class UserSettings
    {
        public string LastProjPath { get; set; } = string.Empty;
        public string ProjName { get; set; } = string.Empty;
        public string ProjPath { get; set; } = string.Empty;

        // Folder whose sub-folders are treated as projects in the project tree.
        // Empty = fall back to the legacy default (C:\Temp) if it exists.
        // See ProjectsFolder.Resolve.
        public string ProjectsRoot { get; set; } = string.Empty;

        public Dictionary<string, ProjectSettings> Projects { get; set; } = [];
        public Dictionary<string, ShpPathEntry> ShpPaths { get; set; } = new(StringComparer.OrdinalIgnoreCase);


        public override string ToString() => $"{{ ProjPath: \"{ProjPath}\" }}";
    }


    public class ShpPathEntry
    {
        public DateTime LastOpened { get; set; }
        public string LayerType { get; set; } = string.Empty;
    }


    public class ProjectSettings
    {
        public string ProjName { get; set; } = string.Empty;
        public string ProjRoot { get; set; } = string.Empty;
        public string ProjPath { get; set; } = string.Empty;
        public string ModelName { get; set; } = string.Empty;
        
        
        // ModelKind: "1D", "2D" or "Mixed" - what kind of model this project is, and the plan
        // file it was read from. Written once (see ModelDimensionsStore) so nothing
        // has to open the HDF again to find out.
        public string ModelKind { get; set; } = string.Empty;
        public string ModelKindPlan { get; set; } = string.Empty;

        public string DssPath { get; set; } = string.Empty;
        public string DssPathB { get; set; } = string.Empty;



        public string HdfPathA { get; set; } = string.Empty;
        public string HdfPathB { get; set; } = string.Empty;
        public string PlanNameA { get; set; } = string.Empty;
        public string PlanNameB { get; set; } = string.Empty;
        public string ProName { get; set; } = string.Empty;
        public string HmsPath { get; set; } = string.Empty;
        public string SelectedHmsRun { get; set; } = string.Empty;
        public string SelectedHmsRunB { get; set; } = string.Empty;

        public List<string> SelectedReaches { get; set; } = [];
        public DateTime LastOpened { get; set; } = DateTime.MinValue;
        public int OpenOrder { get; set; } = 0;

        
        public string SpatialBndyPath { get; set; } = string.Empty;
        public string SpatialXsPath { get; set; } = string.Empty;
        public string SpatialRiverPath { get; set; } = string.Empty;

        // User-supplied overlay (shp / gpkg / geojson / kml) drawn on the map.
        // Any number of files; UserGeometryPath is the old single-file field, read for
        // migration only (see GetUserGeometryPaths / SetUserGeometryPaths).
        public List<string> UserGeometryPaths { get; set; } = [];
        public string UserGeometryPath { get; set; } = string.Empty;

        public List<string> GetUserGeometryPaths()
        {
            var list = new List<string>(UserGeometryPaths);
            if (!string.IsNullOrEmpty(UserGeometryPath) &&
                !list.Contains(UserGeometryPath, StringComparer.OrdinalIgnoreCase))
                list.Insert(0, UserGeometryPath);
            return list;
        }

        public void SetUserGeometryPaths(List<string> paths)
        {
            UserGeometryPaths = paths;
            UserGeometryPath = string.Empty;
        }

        // Last map view for this project (Web Mercator centre + resolution),
        // restored when the project is reopened.
        public SavedMapView? MapView { get; set; } = null;

        public int? SourceEpsg { get; set; } = null;
        public bool NhdBoundaryDeclined { get; set; } = false;


        // USGS nearest-gage — static identity/location, fetched once ever per project
        public string GageSiteNo { get; set; } = string.Empty;
        public string GageName { get; set; } = string.Empty;
        public double GageLat { get; set; } = 0;
        public double GageLon { get; set; } = 0;
        public double GageDistanceMiles { get; set; } = 0;
        public string GageHucCode { get; set; } = string.Empty;
        public double? GageDrainageAreaSqMi { get; set; } = null;
        public bool GageLookupAttempted { get; set; } = false;



        public double? OmegaArea { get; set; } = null;
        public double? OmegaSlope { get; set; } = null;
        public double? OmegaPrecip { get; set; } = null;
        public double? OmegaValue { get; set; } = null;
    }


    public class SavedMapView
    {
        public double CenterX { get; set; }
        public double CenterY { get; set; }
        public double Resolution { get; set; }
    }


    public class GeometryPathEntry
    {
        public string ShpPath { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Directory { get; set; } = string.Empty;
        public string LayerType { get; set; } = string.Empty;
        public DateTime LastOpened { get; set; }
    }


    public interface IUserSettingsRepo
    {
        Task<UserSettings> GetSettings();
        Task<UserSettings> GetSettingsFresh();
        Task SaveSettings(UserSettings userSettings);

        /// <summary>
        /// Applies <paramref name="change"/> to the shared settings instance and
        /// saves, all under the repo's lock, so concurrent writers can't lose
        /// each other's changes.
        /// </summary>
        Task UpdateSettings(Action<UserSettings> change);
    }


    public class RecentProjectEntry
    {
        public string Key { get; set; } = string.Empty;

        public string ProjName { get; set; } = string.Empty;

        public DateTime LastOpened { get; set; }

        public bool IsActive { get; set; }
    }


    public sealed class FileSystemUserSettingsRepo : IUserSettingsRepo
    {
        private const string AppName = "HydroExplorer";
        private const string SettingsFileName = "userSettings.json";

        private readonly string _settingsFolderPath = GetSettingsFolderPath();
        private readonly string _settingsFilePath = GetSettingsFilePath();

        private readonly Lock _lock = new();
        private UserSettings? _cache;
        private DateTime _diskStamp = DateTime.MinValue;   // file write time our cache matches

        public Task<UserSettings> GetSettings()
        {
            lock (_lock)
            {
                if (_cache != null) return Task.FromResult(_cache);

                if (!File.Exists(_settingsFilePath))
                {
                    _cache = new UserSettings();
                    SaveSettingsInternal(_cache);
                    return Task.FromResult(_cache);
                }

                var fileInfo = new FileInfo(_settingsFilePath);
                if (fileInfo.Length == 0)
                {
                    _cache = new UserSettings();
                    SaveSettingsInternal(_cache);
                    return Task.FromResult(_cache);
                }

                using var stream = new FileStream(
                    _settingsFilePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read);

                _cache = JsonSerializer.Deserialize<UserSettings>(stream)
                    ?? throw new InvalidOperationException("Can't deserialize user settings");
                _diskStamp = File.GetLastWriteTimeUtc(_settingsFilePath);

                return Task.FromResult(_cache);
            }
        }

        // This app is the only writer of the file, so the cached instance is always
        // current. Every caller must get that SAME instance: handing out a fresh copy
        // let two callers edit different objects and the last save silently dropped
        // the other's changes. Only a change made to the file from outside the app
        // (hand edit) causes a reload.
        public Task<UserSettings> GetSettingsFresh()
        {
            lock (_lock)
            {
                if (_cache != null && File.Exists(_settingsFilePath) &&
                    File.GetLastWriteTimeUtc(_settingsFilePath) != _diskStamp)
                    _cache = null;
            }
            return GetSettings();
        }

        public Task SaveSettings(UserSettings userSettings)
        {
            lock (_lock)
            {
                _cache = userSettings;
                SaveSettingsInternal(userSettings);
            }
            return Task.CompletedTask;
        }

        public async Task UpdateSettings(Action<UserSettings> change)
        {
            var settings = await GetSettings();
            lock (_lock)
            {
                change(settings);
                _cache = settings;
                SaveSettingsInternal(settings);
            }
        }

        private void SaveSettingsInternal(UserSettings userSettings)
        {
            if (!Directory.Exists(_settingsFolderPath))
                Directory.CreateDirectory(_settingsFolderPath);

            // Serialise first (retrying if another thread is mid-edit of a collection),
            // then replace the file in one step so a crash can't leave it half-written.
            string json = string.Empty;
            for (int i = 0; ; i++)
            {
                try { json = JsonSerializer.Serialize(userSettings); break; }
                catch (InvalidOperationException) when (i < 4) { Thread.Sleep(20); }
            }

            const int maxRetries = 3;
            string tmp = _settingsFilePath + ".tmp";
            for (int i = 0; i < maxRetries; i++)
            {
                try
                {
                    File.WriteAllText(tmp, json);
                    File.Move(tmp, _settingsFilePath, overwrite: true);
                    _diskStamp = File.GetLastWriteTimeUtc(_settingsFilePath);
                    return;
                }
                catch (IOException) when (i < maxRetries - 1)
                {
                    Thread.Sleep(100);
                }
            }
        }

        private static string GetSettingsFolderPath()
        {
            var appDataFolder = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(appDataFolder, AppName);
        }

        private static string GetSettingsFilePath()
        {
            var settingsFolder = GetSettingsFolderPath();
            return Path.Combine(settingsFolder, SettingsFileName);
        }
    }
}