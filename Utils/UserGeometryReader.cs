using HydroExplorer.Helpers;
using Microsoft.Data.Sqlite;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace HydroExplorer.Utils
{
    /// <summary>Geometries read from a user-supplied file, all in WGS84 lon/lat.</summary>
    public sealed class UserGeometryResult
    {
        public List<Geometry> Geometries { get; } = [];

        /// <summary>True if the file held more than <see cref="UserGeometryReader.MaxFeatures"/> features.</summary>
        public bool Truncated { get; set; }
    }

    /// <summary>
    /// Reads "user geometry" overlays (anything the user wants drawn on the map
    /// alongside the model) from common vector formats: Shapefile, GeoPackage,
    /// GeoJSON, KML/KMZ. Always returns WGS84 lon/lat so the map can project it.
    ///
    /// Not supported (needs a native GIS library): DXF/DWG, File Geodatabase,
    /// FlatGeobuf. Convert those to GeoPackage in QGIS.
    /// </summary>
    public static class UserGeometryReader
    {
        public const int MaxFeatures = 50_000;

        public const string DialogFilter =
            "All supported vector files|*.shp;*.gpkg;*.geojson;*.json;*.kml;*.kmz" +
            "|Shapefile (*.shp)|*.shp" +
            "|GeoPackage (*.gpkg)|*.gpkg" +
            "|GeoJSON (*.geojson;*.json)|*.geojson;*.json" +
            "|KML / KMZ (*.kml;*.kmz)|*.kml;*.kmz" +
            "|All Files (*.*)|*.*";

        /// <summary>
        /// Reads <paramref name="path"/> and returns its geometries as WGS84 lon/lat.
        /// <paramref name="fallbackEpsg"/> (the project's known source EPSG) is only
        /// used for files that carry no coordinate system of their own and whose
        /// coordinates are clearly not lon/lat. Throws <see cref="InvalidOperationException"/>
        /// with a user-presentable message when the file can't be used.
        /// This does blocking work (and, for projected data, a blocking web lookup for
        /// the CRS definition) - call it from a background thread.
        /// </summary>
        public static UserGeometryResult ReadAsLonLat(string path, int? fallbackEpsg)
        {
            if (!File.Exists(path))
                throw new InvalidOperationException($"File not found: {path}");

            var result = new UserGeometryResult();
            string ext = Path.GetExtension(path).ToLowerInvariant();

            switch (ext)
            {
                case ".shp": ReadShapefile(path, result, fallbackEpsg); break;
                case ".gpkg": ReadGeoPackage(path, result, fallbackEpsg); break;
                case ".geojson":
                case ".json": ReadGeoJson(path, result, fallbackEpsg); break;
                case ".kml":
                case ".kmz": ReadKml(path, result); break;
                default:
                    throw new InvalidOperationException(
                        $"'{ext}' files aren't supported. Use Shapefile, GeoPackage, GeoJSON or KML.");
            }

            if (result.Geometries.Count == 0)
                throw new InvalidOperationException("No geometry was found in that file.");

            return result;
        }


        // ── Shapefile ────────────────────────────────────────────────────────

        private static void ReadShapefile(string path, UserGeometryResult result, int? fallbackEpsg)
        {
            var geoms = new List<Geometry>();
            using (var reader = new ShapefileDataReader(path, GeometryFactory.Default))
            {
                while (reader.Read())
                {
                    if (geoms.Count >= MaxFeatures) { result.Truncated = true; break; }
                    if (reader.Geometry is { IsEmpty: false } g) geoms.Add(g);
                }
            }

            string prj = Path.ChangeExtension(path, ".prj");
            string? wkt = File.Exists(prj) ? File.ReadAllText(prj) : null;

            AddAsLonLat(result, geoms, [wkt], fallbackEpsg, Path.GetFileName(path));
        }


        // ── GeoPackage ───────────────────────────────────────────────────────

        private static readonly object _sqliteInitLock = new();
        private static bool _sqliteInitialised;

        private static void EnsureSqliteInitialised()
        {
            // Microsoft.Data.Sqlite.Core needs a SQLite provider chosen once per process.
            lock (_sqliteInitLock)
            {
                if (_sqliteInitialised) return;
                SQLitePCL.Batteries_V2.Init();
                _sqliteInitialised = true;
            }
        }

        private static void ReadGeoPackage(string path, UserGeometryResult result, int? fallbackEpsg)
        {
            EnsureSqliteInitialised();

            var csb = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly };
            using var conn = new SqliteConnection(csb.ToString());
            conn.Open();

            var layers = new List<(string Table, string Column, int Srs)>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT table_name, column_name, srs_id FROM gpkg_geometry_columns";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    layers.Add((r.GetString(0), r.GetString(1), r.GetInt32(2)));
            }

            if (layers.Count == 0)
                throw new InvalidOperationException("That GeoPackage has no vector (feature) layers.");

            int total = 0;
            foreach (var (table, column, srs) in layers)
            {
                // Only read real tables. A crafted file could name a VIEW here, which
                // would make us execute whatever query the file's author put in it.
                using (var check = conn.CreateCommand())
                {
                    check.CommandText = "SELECT type FROM sqlite_master WHERE name = $n";
                    check.Parameters.AddWithValue("$n", table);
                    if (!string.Equals(check.ExecuteScalar() as string, "table", StringComparison.OrdinalIgnoreCase))
                        continue;
                }

                var geoms = new List<Geometry>();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = $"SELECT \"{column.Replace("\"", "\"\"")}\" FROM \"{table.Replace("\"", "\"\"")}\"";
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        if (total + geoms.Count >= MaxFeatures) { result.Truncated = true; break; }
                        if (r.IsDBNull(0)) continue;

                        var g = ParseGpkgGeometry((byte[])r[0]);
                        if (g is { IsEmpty: false }) geoms.Add(g);
                    }
                }

                total += geoms.Count;
                AddAsLonLat(result, geoms, GpkgSrsCandidates(conn, srs), fallbackEpsg, $"{Path.GetFileName(path)} / {table}");
            }
        }

        /// <summary>The file's own CRS definition first, then the EPSG registry by code.</summary>
        private static List<string?> GpkgSrsCandidates(SqliteConnection conn, int srsId)
        {
            var list = new List<string?>();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT organization, organization_coordsys_id, definition FROM gpkg_spatial_ref_sys WHERE srs_id = $id";
            cmd.Parameters.AddWithValue("$id", srsId);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return list;

            string org = r.IsDBNull(0) ? "" : r.GetString(0);
            int code = r.IsDBNull(1) ? 0 : r.GetInt32(1);
            string def = r.IsDBNull(2) ? "" : r.GetString(2);

            if (!string.IsNullOrWhiteSpace(def) && !def.Equals("undefined", StringComparison.OrdinalIgnoreCase))
                list.Add(def);

            if (org.Equals("EPSG", StringComparison.OrdinalIgnoreCase) && code > 0)
                list.Add($"EPSG:{code}"); // resolved lazily by AddAsLonLat

            return list;
        }

        /// <summary>GeoPackageBinary: 'GP' header (+ optional envelope) followed by standard WKB.</summary>
        private static Geometry? ParseGpkgGeometry(byte[] blob)
        {
            if (blob.Length < 8 || blob[0] != 0x47 || blob[1] != 0x50) return null;

            byte flags = blob[3];
            if (((flags >> 4) & 1) == 1) return null; // empty geometry

            int envelopeKind = (flags >> 1) & 0x07;
            int envelopeBytes = envelopeKind switch { 0 => 0, 1 => 32, 2 => 48, 3 => 48, 4 => 64, _ => -1 };
            if (envelopeBytes < 0) return null;

            int wkbStart = 8 + envelopeBytes;
            if (blob.Length <= wkbStart) return null;

            var wkb = new byte[blob.Length - wkbStart];
            Buffer.BlockCopy(blob, wkbStart, wkb, 0, wkb.Length);
            return new WKBReader().Read(wkb);
        }


        // ── GeoJSON ──────────────────────────────────────────────────────────

        private static void ReadGeoJson(string path, UserGeometryResult result, int? fallbackEpsg)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path),
                new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });

            var geoms = new List<Geometry>();
            CollectGeoJson(doc.RootElement, geoms, result);

            // RFC 7946 GeoJSON is always WGS84. Older files may declare another CRS.
            string? wkt = null;
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("crs", out var crs) &&
                crs.TryGetProperty("properties", out var props) &&
                props.TryGetProperty("name", out var nameEl))
            {
                var m = Regex.Match(nameEl.GetString() ?? "", @"EPSG:{1,2}(\d+)", RegexOptions.IgnoreCase);
                if (m.Success && int.TryParse(m.Groups[1].Value, out int epsg) && epsg != 4326)
                    wkt = $"EPSG:{epsg}";
            }

            AddAsLonLat(result, geoms, wkt == null ? Array.Empty<string?>() : new string?[] { wkt }, fallbackEpsg ?? 4326, Path.GetFileName(path),
                assumeLonLatWhenUnknown: wkt == null);
        }

        private static void CollectGeoJson(JsonElement el, List<Geometry> sink, UserGeometryResult result)
        {
            if (el.ValueKind != JsonValueKind.Object || sink.Count >= MaxFeatures)
            {
                if (sink.Count >= MaxFeatures) result.Truncated = true;
                return;
            }

            string type = el.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
            switch (type)
            {
                case "FeatureCollection":
                    if (el.TryGetProperty("features", out var feats) && feats.ValueKind == JsonValueKind.Array)
                        foreach (var f in feats.EnumerateArray()) CollectGeoJson(f, sink, result);
                    break;

                case "Feature":
                    if (el.TryGetProperty("geometry", out var geom) && geom.ValueKind == JsonValueKind.Object)
                        CollectGeoJson(geom, sink, result);
                    break;

                default:
                    var g = ParseGeoJsonGeometry(el);
                    if (g is { IsEmpty: false }) sink.Add(g);
                    break;
            }
        }

        private static Geometry? ParseGeoJsonGeometry(JsonElement el)
        {
            var f = GeometryFactory.Default;
            string type = el.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";

            if (type == "GeometryCollection")
            {
                if (!el.TryGetProperty("geometries", out var gs)) return null;
                var parts = gs.EnumerateArray().Select(ParseGeoJsonGeometry).OfType<Geometry>().ToArray();
                return f.CreateGeometryCollection(parts);
            }

            if (!el.TryGetProperty("coordinates", out var c)) return null;

            static Coordinate Pt(JsonElement a) => new(a[0].GetDouble(), a[1].GetDouble());
            static Coordinate[] Line(JsonElement a) => a.EnumerateArray().Select(Pt).ToArray();
            LinearRing Ring(JsonElement a)
            {
                var pts = Line(a).ToList();
                if (pts.Count > 0 && !pts[0].Equals2D(pts[^1])) pts.Add(pts[0].Copy());
                return f.CreateLinearRing(pts.ToArray());
            }
            Polygon Poly(JsonElement a)
            {
                var rings = a.EnumerateArray().Select(Ring).ToArray();
                return f.CreatePolygon(rings[0], rings.Skip(1).ToArray());
            }

            return type switch
            {
                "Point" => f.CreatePoint(Pt(c)),
                "MultiPoint" => f.CreateMultiPointFromCoords(Line(c)),
                "LineString" => f.CreateLineString(Line(c)),
                "MultiLineString" => f.CreateMultiLineString(c.EnumerateArray().Select(a => f.CreateLineString(Line(a))).ToArray()),
                "Polygon" => Poly(c),
                "MultiPolygon" => f.CreateMultiPolygon(c.EnumerateArray().Select(Poly).ToArray()),
                _ => null
            };
        }


        // ── KML / KMZ ────────────────────────────────────────────────────────

        private static void ReadKml(string path, UserGeometryResult result)
        {
            XDocument doc;
            if (path.EndsWith(".kmz", StringComparison.OrdinalIgnoreCase))
            {
                using var zip = ZipFile.OpenRead(path);
                var entry = zip.Entries.FirstOrDefault(e => e.Name.EndsWith(".kml", StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException("That KMZ doesn't contain a .kml file.");
                using var s = entry.Open();
                doc = XDocument.Load(s);
            }
            else doc = XDocument.Load(path);

            var geoms = new List<Geometry>();
            foreach (var placemark in doc.Descendants().Where(e => e.Name.LocalName == "Placemark"))
            {
                if (geoms.Count >= MaxFeatures) { result.Truncated = true; break; }
                foreach (var g in placemark.Elements().Select(ParseKmlGeometry).OfType<Geometry>())
                    if (!g.IsEmpty) geoms.Add(g);
            }

            // KML is always WGS84 lon/lat.
            AddAsLonLat(result, geoms, [], null, Path.GetFileName(path), assumeLonLatWhenUnknown: true);
        }

        private static Geometry? ParseKmlGeometry(XElement el)
        {
            var f = GeometryFactory.Default;

            static Coordinate[] Coords(XElement e)
            {
                var text = e.Descendants().FirstOrDefault(x => x.Name.LocalName == "coordinates")?.Value ?? "";
                return text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                    .Select(t => t.Split(','))
                    .Where(parts => parts.Length >= 2)
                    .Select(parts => new Coordinate(
                        double.Parse(parts[0], CultureInfo.InvariantCulture),
                        double.Parse(parts[1], CultureInfo.InvariantCulture)))
                    .ToArray();
            }

            LinearRing RingOf(XElement boundary)
            {
                var pts = Coords(boundary).ToList();
                if (pts.Count > 0 && !pts[0].Equals2D(pts[^1])) pts.Add(pts[0].Copy());
                return f.CreateLinearRing(pts.ToArray());
            }

            switch (el.Name.LocalName)
            {
                case "Point":
                    var pt = Coords(el);
                    return pt.Length > 0 ? f.CreatePoint(pt[0]) : null;

                case "LineString":
                case "LinearRing":
                    return f.CreateLineString(Coords(el));

                case "Polygon":
                    var outer = el.Elements().FirstOrDefault(x => x.Name.LocalName == "outerBoundaryIs");
                    if (outer == null) return null;
                    var holes = el.Elements().Where(x => x.Name.LocalName == "innerBoundaryIs").Select(RingOf).ToArray();
                    return f.CreatePolygon(RingOf(outer), holes);

                case "MultiGeometry":
                    var parts = el.Elements().Select(ParseKmlGeometry).OfType<Geometry>().ToArray();
                    return f.CreateGeometryCollection(parts);

                default:
                    return null;
            }
        }


        // ── CRS handling ─────────────────────────────────────────────────────

        /// <summary>
        /// Reprojects <paramref name="geoms"/> to WGS84 lon/lat and appends them to
        /// <paramref name="result"/>. <paramref name="srcCandidates"/> are tried in order
        /// (WKT text, or "EPSG:nnnn" to look the definition up); when none is supplied the
        /// data is accepted as-is only if it already looks like lon/lat.
        /// </summary>
        private static void AddAsLonLat(
            UserGeometryResult result, List<Geometry> geoms, IEnumerable<string?> srcCandidates,
            int? fallbackEpsg, string label, bool assumeLonLatWhenUnknown = false)
        {
            if (geoms.Count == 0) return;

            var candidates = srcCandidates.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c!).ToList();

            if (candidates.Count == 0)
            {
                if (assumeLonLatWhenUnknown || LooksLikeLonLat(geoms))
                {
                    result.Geometries.AddRange(geoms);
                    return;
                }

                if (fallbackEpsg is > 0) candidates.Add($"EPSG:{fallbackEpsg}");
                else
                    throw new InvalidOperationException(
                        $"{label} has no coordinate system and its coordinates aren't lon/lat. " +
                        "Add a .prj file (or save it with a CRS) and try again.");
            }

            string targetWkt = GISUtil.FetchWkt(4326);
            if (string.IsNullOrEmpty(targetWkt))
                throw new InvalidOperationException(
                    "Couldn't look up the WGS84 definition (needs an internet connection) to reproject this file.");

            Exception? lastError = null;
            foreach (var candidate in candidates)
            {
                try
                {
                    string wkt = candidate.StartsWith("EPSG:", StringComparison.OrdinalIgnoreCase)
                        ? GISUtil.FetchWkt(int.Parse(candidate.AsSpan(5), CultureInfo.InvariantCulture))
                        : candidate;
                    if (string.IsNullOrEmpty(wkt)) continue;

                    if (GISUtil.TryGetEpsgFromWkt(wkt) == 4326)
                    {
                        result.Geometries.AddRange(geoms);
                        return;
                    }

                    var transform = GISUtil.CreateTransformation(wkt, targetWkt);
                    foreach (var g in geoms)
                        result.Geometries.Add(MapCoordinates(g, c => GISUtil.Reproject(c, transform)));
                    return;
                }
                catch (Exception ex)
                {
                    lastError = ex; // try the next definition
                }
            }

            throw new InvalidOperationException(
                $"Couldn't reproject {label}: {lastError?.Message ?? "its coordinate system could not be resolved"}");
        }

        private static bool LooksLikeLonLat(List<Geometry> geoms)
        {
            var env = new Envelope();
            foreach (var g in geoms) env.ExpandToInclude(g.EnvelopeInternal);
            return env.MinX >= -180 && env.MaxX <= 180 && env.MinY >= -90 && env.MaxY <= 90;
        }

        /// <summary>Rebuilds a geometry with every coordinate passed through <paramref name="map"/>.</summary>
        public static Geometry MapCoordinates(Geometry g, Func<Coordinate, Coordinate> map)
        {
            var f = GeometryFactory.Default;
            Coordinate[] Pts(Geometry x) => x.Coordinates.Select(map).ToArray();

            switch (g)
            {
                case Point p:
                    return f.CreatePoint(map(p.Coordinate));
                case LinearRing lr:
                    return f.CreateLinearRing(Pts(lr));
                case LineString ls:
                    return f.CreateLineString(Pts(ls));
                case Polygon pg:
                    return f.CreatePolygon(
                        (LinearRing)MapCoordinates(pg.ExteriorRing, map),
                        pg.InteriorRings.Select(h => (LinearRing)MapCoordinates(h, map)).ToArray());
                case MultiPoint mp:
                    return f.CreateMultiPoint(mp.Geometries.Select(x => (Point)MapCoordinates(x, map)).ToArray());
                case MultiLineString mls:
                    return f.CreateMultiLineString(mls.Geometries.Select(x => (LineString)MapCoordinates(x, map)).ToArray());
                case MultiPolygon mpg:
                    return f.CreateMultiPolygon(mpg.Geometries.Select(x => (Polygon)MapCoordinates(x, map)).ToArray());
                default:
                    return f.CreateGeometryCollection(g is GeometryCollection gc
                        ? gc.Geometries.Select(x => MapCoordinates(x, map)).ToArray()
                        : Array.Empty<Geometry>());
            }
        }
    }
}
