using HydroExplorer.Utils;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using PureHDF;
using PureHDF.VOL.Native;
using System.IO;

namespace HydroExplorer.Helpers
{
    /// <summary>
    /// Builds a boundary shapefile (WGS84) from the 2D flow area perimeters in a HEC-RAS
    /// geometry HDF (/Geometry/2D Flow Areas/Polygon Points). Used as the project
    /// boundary when there are no HMS subbasins to derive one from.
    /// </summary>
    public static class ExporterPerimeter2D
    {
        private static readonly GeometryFactory GeomFactory = new();

        /// <param name="srcWkt">Coordinate system the HDF coordinates are in.</param>
        public static bool Export(string geomHdfPath, string outputShpPath, string srcWkt)
        {
            try
            {
                using var file = HecRasHdfReader.OpenHdf(geomHdfPath);
                var group = file.Group("/Geometry/2D Flow Areas");

                double[] allPoints = group.Dataset("Polygon Points").Read<double[]>();
                int[] polyInfo = group.Dataset("Polygon Info").Read<int[]>();
                var attributes = group.Dataset("Attributes").Read<Dictionary<string, object>[]>();

                string tgtWkt = GISUtil.FetchWkt(4326);
                var transform = GISUtil.CreateTransformation(srcWkt, tgtWkt);

                var features = new List<IFeature>();
                for (int i = 0; i < attributes.Length; i++)
                {
                    int start = polyInfo[i * 4];
                    int count = polyInfo[i * 4 + 1];
                    if (count < 3) continue;

                    var coords = new List<Coordinate>(count + 1);
                    for (int j = 0; j < count; j++)
                    {
                        var raw = new Coordinate(allPoints[(start + j) * 2], allPoints[(start + j) * 2 + 1]);
                        coords.Add(GISUtil.Reproject(raw, transform));
                    }
                    if (!coords[0].Equals2D(coords[^1])) coords.Add(coords[0].Copy());

                    // Shapefile outer rings are clockwise.
                    double area2 = 0;
                    for (int j = 0; j < coords.Count - 1; j++)
                        area2 += coords[j].X * coords[j + 1].Y - coords[j + 1].X * coords[j].Y;
                    if (area2 > 0) coords.Reverse();

                    string name = attributes[i].TryGetValue("Name", out var n)
                        ? n?.ToString()?.Trim().TrimEnd('\0').Trim() ?? string.Empty
                        : string.Empty;

                    features.Add(new Feature(
                        GeomFactory.CreatePolygon(coords.ToArray()),
                        new AttributesTable { { "Name", name } }));
                }

                if (features.Count == 0) return false;

                var header = ShapefileDataWriter.GetHeader(features[0], features.Count);
                var writer = new ShapefileDataWriter(outputShpPath, GeomFactory) { Header = header };
                writer.Write(features);
                GISUtil.WriteShpPrj(outputShpPath, 4326);
                return File.Exists(outputShpPath);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"ExporterPerimeter2D.Export failed: {ex.Message}");
                return false;
            }
        }
    }
}
