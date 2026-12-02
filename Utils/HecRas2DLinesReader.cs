using PureHDF;
using PureHDF.VOL.Native;
using System.ComponentModel;
using System.IO;

namespace HydroExplorer.Utils
{
    public enum Line2DKind { Profile, Reference }

    /// <summary>One profile line or reference line from a 2D geometry HDF.</summary>
    public class Line2DItem : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        public string Name { get; init; } = string.Empty;
        public string Area { get; init; } = string.Empty;
        public Line2DKind Kind { get; init; }

        /// <summary>x0,y0,x1,y1,... in the model's own projection.</summary>
        public double[] Points { get; init; } = [];
        public double Length { get; init; }

        public string Key => $"{Kind}|{Area}|{Name}";

        private bool _isChecked;
        public bool IsChecked
        {
            get => _isChecked;
            set
            {
                if (_isChecked == value) return;
                _isChecked = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
            }
        }
    }

    /// <summary>Time series for one reference line (unsteady plans only).</summary>
    public class RefLineSeries
    {
        public string Name { get; init; } = string.Empty;
        public double[] TimeHours { get; init; } = [];
        public double[] Wse { get; init; } = [];
        public double[] Flow { get; init; } = [];
    }

    /// <summary>
    /// Reads 2D profile lines / reference lines from RAS 6.x HDF files, using the
    /// standard layout:
    ///   geometry: /Geometry/Profile Lines and /Geometry/Reference Lines
    ///             (Attributes, Polyline Info, Polyline Points — same layout as cross sections)
    ///   results:  .../Unsteady Time Series/Reference Lines/{Name, Flow, Water Surface}
    /// Every read is guarded: a missing group/dataset just yields an empty result.
    /// Not thread-safe against other PureHDF reads — call from the UI thread like the
    /// rest of the app's HDF access.
    /// </summary>
    public static class HecRas2DLinesReader
    {
        private const string TimeSeriesBase =
            "/Results/Unsteady/Output/Output Blocks/Base Output/Unsteady Time Series/";

        public static List<Line2DItem> ReadLines(string? geomHdfPath)
        {
            var lines = new List<Line2DItem>();
            if (string.IsNullOrEmpty(geomHdfPath) || !File.Exists(geomHdfPath)) return lines;

            try
            {
                using var file = HecRasHdfReader.OpenHdf(geomHdfPath!);
                ReadGroup(file, "/Geometry/Profile Lines", Line2DKind.Profile, lines);
                ReadGroup(file, "/Geometry/Reference Lines", Line2DKind.Reference, lines);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"HecRas2DLinesReader.ReadLines failed: {ex.Message}");
            }
            return lines;
        }

        /// <summary>
        /// Profile lines are not stored in the geometry HDF of every model. When the HDF has
        /// none, look for shapefiles with "profile" in the name under the project folder
        /// (up to six levels deep) and read their lines, converting to the model's projection
        /// (<paramref name="modelWkt"/>, from the geometry HDF) when the .prj differs.
        /// </summary>
        public static List<Line2DItem> ReadProfileShapefiles(string? projDir, Func<string?> modelWkt)
        {
            var items = new List<Line2DItem>();
            if (string.IsNullOrEmpty(projDir) || !Directory.Exists(projDir)) return items;

            try
            {
                var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 6, IgnoreInaccessible = true };
                string? modelCrs = null;
                bool modelCrsRead = false;

                foreach (var shp in Directory.EnumerateFiles(projDir, "*.shp", options)
                             .Where(f => Path.GetFileNameWithoutExtension(f).Contains("profile", StringComparison.OrdinalIgnoreCase))
                             .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        string prj = Path.ChangeExtension(shp, ".prj");
                        string? fileWkt = File.Exists(prj) ? File.ReadAllText(prj) : null;
                        ProjNet.CoordinateSystems.Transformations.ICoordinateTransformation? transform = null;
                        if (!string.IsNullOrWhiteSpace(fileWkt))
                        {
                            if (!modelCrsRead) { modelCrs = modelWkt(); modelCrsRead = true; }
                            if (!string.IsNullOrWhiteSpace(modelCrs) && !string.Equals(fileWkt.Trim(), modelCrs.Trim(), StringComparison.Ordinal))
                                transform = HydroExplorer.Helpers.GISUtil.CreateTransformation(fileWkt, modelCrs);
                        }

                        string stem = Path.GetFileNameWithoutExtension(shp);
                        int nameField = -1;
                        int n = 0;
                        using var reader = new NetTopologySuite.IO.ShapefileDataReader(shp, NetTopologySuite.Geometries.GeometryFactory.Default);
                        for (int i = 0; i < reader.FieldCount; i++)
                            if (string.Equals(reader.GetName(i), "Name", StringComparison.OrdinalIgnoreCase)) nameField = i;

                        while (reader.Read())
                        {
                            n++;
                            if (reader.Geometry is not { IsEmpty: false } geom) continue;
                            string baseName = nameField >= 0 ? reader.GetValue(nameField)?.ToString()?.Trim() ?? string.Empty : string.Empty;
                            if (string.IsNullOrEmpty(baseName)) baseName = $"{stem} {n}";

                            int part = 0;
                            for (int g = 0; g < geom.NumGeometries; g++)
                            {
                                if (geom.GetGeometryN(g) is not NetTopologySuite.Geometries.LineString ls || ls.NumPoints < 2) continue;
                                part++;
                                var pts = new double[ls.NumPoints * 2];
                                double length = 0;
                                for (int j = 0; j < ls.NumPoints; j++)
                                {
                                    var c = ls.GetCoordinateN(j);
                                    if (transform != null) c = HydroExplorer.Helpers.GISUtil.Reproject(c, transform);
                                    pts[j * 2] = c.X;
                                    pts[j * 2 + 1] = c.Y;
                                    if (j > 0)
                                        length += Math.Sqrt(Math.Pow(pts[j * 2] - pts[(j - 1) * 2], 2) + Math.Pow(pts[j * 2 + 1] - pts[(j - 1) * 2 + 1], 2));
                                }
                                items.Add(new Line2DItem
                                {
                                    Name = geom.NumGeometries > 1 ? $"{baseName} ({part})" : baseName,
                                    Area = string.Empty,
                                    Kind = Line2DKind.Profile,
                                    Points = pts,
                                    Length = length
                                });
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"HecRas2DLinesReader: profile shapefile '{shp}' failed: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"HecRas2DLinesReader.ReadProfileShapefiles failed: {ex.Message}");
            }
            System.Diagnostics.Debug.WriteLine(
                $"HecRas2DLinesReader: {items.Count} profile line(s) from shapefiles under '{projDir}'.");
            return items;
        }

        private static void ReadGroup(NativeFile file, string groupPath, Line2DKind kind, List<Line2DItem> output)
        {
            try
            {
                if (!HasGroup(file, groupPath)) return;

                var group = file.Group(groupPath);
                double[] allPoints = group.Dataset("Polyline Points").Read<double[]>();
                int[] polyInfo = group.Dataset("Polyline Info").Read<int[]>();
                var attributes = group.Dataset("Attributes").Read<Dictionary<string, object>[]>();

                for (int i = 0; i < attributes.Length; i++)
                {
                    int start = polyInfo[i * 4];
                    int count = polyInfo[i * 4 + 1];
                    if (count < 2) continue;

                    var pts = new double[count * 2];
                    double length = 0;
                    for (int j = 0; j < count; j++)
                    {
                        pts[j * 2] = allPoints[(start + j) * 2];
                        pts[j * 2 + 1] = allPoints[(start + j) * 2 + 1];
                        if (j > 0)
                            length += Math.Sqrt(Math.Pow(pts[j * 2] - pts[(j - 1) * 2], 2) +
                                                Math.Pow(pts[j * 2 + 1] - pts[(j - 1) * 2 + 1], 2));
                    }

                    string name = AttrString(attributes[i], "Name");
                    if (string.IsNullOrEmpty(name)) name = $"{kind} {i + 1}";

                    output.Add(new Line2DItem
                    {
                        Name = name,
                        Area = AttrString(attributes[i], "SA-2D", "SA/2D", "SA 2D", "Flow Area", "Area"),
                        Kind = kind,
                        Points = pts,
                        Length = length
                    });
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"HecRas2DLinesReader.ReadGroup('{groupPath}') failed: {ex.Message}");
            }
        }

        private static string AttrString(Dictionary<string, object> attrs, params string[] keys)
        {
            foreach (var key in keys)
            {
                foreach (var kv in attrs)
                {
                    if (!string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)) continue;
                    return kv.Value?.ToString()?.Trim().TrimEnd('\0').Trim() ?? string.Empty;
                }
            }
            return string.Empty;
        }

        // ── Reference-line hydrographs ───────────────────────────────────────

        /// <summary>
        /// Flow / WSE time series for every reference line in an unsteady plan,
        /// keyed by line name. Empty for steady plans or plans without reference lines.
        /// </summary>
        public static Dictionary<string, RefLineSeries> ReadReferenceSeries(string? planHdfPath)
        {
            var result = new Dictionary<string, RefLineSeries>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(planHdfPath) || !File.Exists(planHdfPath)) return result;

            try
            {
                using var file = HecRasHdfReader.OpenHdf(planHdfPath!);
                string basePath = TimeSeriesBase + "Reference Lines/";
                if (!HasDataset(file, basePath + "Name")) return result;

                string[] names = file.Dataset(basePath + "Name").Read<string[]>();
                double[,]? flow = TryRead2D(file, basePath + "Flow");
                double[,]? wse = TryRead2D(file, basePath + "Water Surface");
                if (flow == null && wse == null) return result;

                int nTime = (flow ?? wse)!.GetLength(0);
                double[] time = TryRead1D(file, TimeSeriesBase + "Time") is { } t && t.Length == nTime
                    ? t.Select(d => d * 24.0).ToArray()          // days -> hours
                    : Enumerable.Range(0, nTime).Select(i => (double)i).ToArray();

                for (int c = 0; c < names.Length; c++)
                {
                    string name = names[c].Trim().TrimEnd('\0').Trim();
                    result[name] = new RefLineSeries
                    {
                        Name = name,
                        TimeHours = time,
                        Flow = Column(flow, c, nTime),
                        Wse = Column(wse, c, nTime)
                    };
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"HecRas2DLinesReader.ReadReferenceSeries failed: {ex.Message}");
            }
            return result;
        }

        private static double[] Column(double[,]? data, int col, int nTime)
        {
            if (data == null || col >= data.GetLength(1)) return [];
            var column = new double[nTime];
            for (int i = 0; i < nTime; i++) column[i] = data[i, col];
            return column;
        }

        // ── Profile lines (sampled from the 2D cell results) ─────────────────

        /// <summary>
        /// Max WSE and terrain along a profile line, taken from the nearest 2D cell
        /// at evenly spaced stations (the plan HDF carries no per-line result, so
        /// this is a cell-resolution approximation; terrain is the cell's minimum
        /// terrain elevation). Stations are measured from the line's first point.
        /// </summary>
        public static (double[] Station, double[] Wse, double[] Terrain) SampleProfile(
            Line2DItem line, IReadOnlyList<HecRas2DCell> cells)
        {
            int nPts = line.Points.Length / 2;
            if (nPts < 2 || line.Length <= 0 || cells.Count == 0) return ([], [], []);

            double tol = Math.Max(line.Length * 0.05, 250);

            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            for (int i = 0; i < nPts; i++)
            {
                minX = Math.Min(minX, line.Points[i * 2]); maxX = Math.Max(maxX, line.Points[i * 2]);
                minY = Math.Min(minY, line.Points[i * 2 + 1]); maxY = Math.Max(maxY, line.Points[i * 2 + 1]);
            }

            var near = cells.Where(c => c.CenterX >= minX - tol && c.CenterX <= maxX + tol &&
                                        c.CenterY >= minY - tol && c.CenterY <= maxY + tol).ToList();
            if (near.Count == 0) return ([], [], []);

            int n = Math.Clamp((int)(line.Length / 50), 25, 300);
            var station = new double[n];
            var wse = new double[n];
            var terrain = new double[n];

            // cumulative length of each vertex
            var cum = new double[nPts];
            for (int i = 1; i < nPts; i++)
                cum[i] = cum[i - 1] + Math.Sqrt(Math.Pow(line.Points[i * 2] - line.Points[(i - 1) * 2], 2) +
                                                Math.Pow(line.Points[i * 2 + 1] - line.Points[(i - 1) * 2 + 1], 2));

            int seg = 1;
            for (int k = 0; k < n; k++)
            {
                double s = line.Length * k / (n - 1);
                while (seg < nPts - 1 && cum[seg] < s) seg++;
                double segLen = cum[seg] - cum[seg - 1];
                double f = segLen > 0 ? (s - cum[seg - 1]) / segLen : 0;
                double x = line.Points[(seg - 1) * 2] + f * (line.Points[seg * 2] - line.Points[(seg - 1) * 2]);
                double y = line.Points[(seg - 1) * 2 + 1] + f * (line.Points[seg * 2 + 1] - line.Points[(seg - 1) * 2 + 1]);

                HecRas2DCell? best = null;
                double bestD2 = tol * tol;
                foreach (var c in near)
                {
                    double d2 = (c.CenterX - x) * (c.CenterX - x) + (c.CenterY - y) * (c.CenterY - y);
                    if (d2 < bestD2) { bestD2 = d2; best = c; }
                }

                station[k] = s;
                wse[k] = best?.MaxWSE ?? double.NaN;
                terrain[k] = best?.MinTerrain ?? double.NaN;
            }
            return (station, wse, terrain);
        }

        // ── Helpers ──────────────────────────────────────────────────────────

        private static double[]? TryRead1D(NativeFile file, string path)
        {
            try { return file.Dataset(path).Read<double[]>(); }
            catch
            {
                try { return file.Dataset(path).Read<float[]>().Select(f => (double)f).ToArray(); }
                catch { return null; }
            }
        }

        private static double[,]? TryRead2D(NativeFile file, string path)
        {
            try
            {
                var f = file.Dataset(path).Read<float[,]>();
                var d = new double[f.GetLength(0), f.GetLength(1)];
                for (int i = 0; i < d.GetLength(0); i++)
                    for (int j = 0; j < d.GetLength(1); j++) d[i, j] = f[i, j];
                return d;
            }
            catch
            {
                try { return file.Dataset(path).Read<double[,]>(); }
                catch { return null; }
            }
        }

        private static bool HasDataset(NativeFile file, string path)
        {
            try { _ = file.Dataset(path); return true; }
            catch { return false; }
        }

        private static bool HasGroup(NativeFile file, string path)
        {
            try { _ = file.Group(path); return true; }
            catch { return false; }
        }
    }
}
