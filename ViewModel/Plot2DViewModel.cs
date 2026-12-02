using HydroExplorer.Themes;
using HydroExplorer.Utils;
using Microsoft.Extensions.DependencyInjection;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Legends;
using OxyPlot.Series;

namespace HydroExplorer.ViewModel
{
    /// <summary>
    /// Bottom plots for the 2D RAS tab, driven by the checked lines in Lines2DViewModel:
    ///   ProfileModel   – max WSE (solid) and terrain (dotted) vs station, per profile line
    ///   ReferenceModel – flow hydrograph (solid, left axis) and WSE (dashed, right axis), per reference line
    /// Models are rebuilt in place (never replaced) like PlotViewModel does.
    /// </summary>
    public class Plot2DViewModel
    {
        private readonly Lines2DViewModel _lines;

        public Lines2DViewModel Lines => _lines;
        public PlotModel ProfileModel { get; } = new();
        public PlotModel ReferenceModel { get; } = new();

        private static readonly OxyColor[] Palette =
        [
            OxyColors.Green, OxyColors.DodgerBlue, OxyColors.Orange, OxyColors.MediumOrchid,
            OxyColors.Crimson, OxyColors.Teal, OxyColors.Gold, OxyColors.HotPink
        ];

        public Plot2DViewModel()
        {
            _lines = App.ServiceProvider.GetRequiredService<Lines2DViewModel>();
            _lines.LinesLoaded += Rebuild;
            _lines.SelectionChanged += Rebuild;
            _lines.ResultsUpdated += Rebuild;
            Rebuild();
        }

        public void Rebuild()
        {
            BuildProfile();
            BuildReference();
        }

        private static void ResetModel(PlotModel model, string title)
        {
            model.Series.Clear();
            model.Axes.Clear();
            model.Annotations.Clear();
            model.Legends.Clear();

            model.Title = title;
            model.TitleColor = OxyColorPalette.Colors["TextAxis"];
            model.TitleFontSize = 11;
            model.DefaultFontSize = 10;
            model.TextColor = OxyColorPalette.Colors["TextAxis"];
            model.PlotMargins = new OxyThickness(48, 5, 48, 40);
            model.PlotAreaBorderColor = OxyColorPalette.Colors["DimGray"];
            model.PlotAreaBorderThickness = new OxyThickness(1);
            model.Legends.Add(new Legend
            {
                LegendPosition = LegendPosition.TopRight,
                LegendTextColor = OxyColorPalette.Colors["TextAxis"],
                LegendBackground = OxyColor.FromAColor(120, OxyColors.Black),
                LegendFontSize = 9,
            });
        }

        private static LinearAxis MakeAxis(AxisPosition pos, string title, string? key = null) => new()
        {
            Position = pos,
            Key = key,
            Title = title,
            TitleColor = OxyColorPalette.Colors["TextAxis"],
            AxislineStyle = LineStyle.Solid,
            AxislineColor = OxyColorPalette.Colors["DimGray"],
            TicklineColor = OxyColorPalette.Colors["DimGray"],
            TextColor = OxyColorPalette.Colors["TextAxis"],
            MajorGridlineStyle = key == "wse" ? LineStyle.None : LineStyle.Solid,
            MajorGridlineColor = OxyColorPalette.Colors["DimGray"],
            FontSize = 10,
        };

        private void BuildProfile()
        {
            var model = ProfileModel;
            ResetModel(model, "Profile lines - max WSE (cell nearest each station)");
            model.Axes.Add(MakeAxis(AxisPosition.Bottom, "Station"));
            model.Axes.Add(MakeAxis(AxisPosition.Left, "Elevation"));

            int color = 0;
            foreach (var line in _lines.ProfileLines.Where(l => l.IsChecked))
            {
                var c = Palette[color++ % Palette.Length];
                if (_lines.Cells == null) continue;

                var (station, wse, terrain) = HecRas2DLinesReader.SampleProfile(line, _lines.Cells);
                if (station.Length == 0) continue;

                var wseSeries = new LineSeries { Title = line.Name, Color = c, StrokeThickness = 2 };
                var terrSeries = new LineSeries
                {
                    Title = null, Color = c, StrokeThickness = 1, LineStyle = LineStyle.Dot
                };
                for (int i = 0; i < station.Length; i++)
                {
                    if (!double.IsNaN(wse[i])) wseSeries.Points.Add(new DataPoint(station[i], wse[i]));
                    if (!double.IsNaN(terrain[i])) terrSeries.Points.Add(new DataPoint(station[i], terrain[i]));
                }
                if (wseSeries.Points.Count > 0) model.Series.Add(wseSeries);
                if (terrSeries.Points.Count > 0) model.Series.Add(terrSeries);
            }
            model.InvalidatePlot(true);
        }

        private void BuildReference()
        {
            var model = ReferenceModel;
            ResetModel(model, "Reference lines - flow (solid) / WSE (dashed)");
            model.Axes.Add(MakeAxis(AxisPosition.Bottom, "Time (hr)"));
            model.Axes.Add(MakeAxis(AxisPosition.Left, "Flow", "flow"));
            model.Axes.Add(MakeAxis(AxisPosition.Right, "WSE", "wse"));

            int color = 0;
            foreach (var line in _lines.ReferenceLines.Where(l => l.IsChecked))
            {
                var c = Palette[color++ % Palette.Length];
                if (!_lines.ReferenceSeries.TryGetValue(line.Name, out var s)) continue;

                if (s.Flow.Length > 0)
                {
                    var flow = new LineSeries { Title = line.Name, Color = c, StrokeThickness = 2, YAxisKey = "flow" };
                    for (int i = 0; i < s.Flow.Length; i++)
                        if (!double.IsNaN(s.Flow[i])) flow.Points.Add(new DataPoint(s.TimeHours[i], s.Flow[i]));
                    model.Series.Add(flow);
                }
                if (s.Wse.Length > 0)
                {
                    var wse = new LineSeries
                    {
                        Title = null, Color = c, StrokeThickness = 1, LineStyle = LineStyle.Dash, YAxisKey = "wse"
                    };
                    for (int i = 0; i < s.Wse.Length; i++)
                        if (!double.IsNaN(s.Wse[i])) wse.Points.Add(new DataPoint(s.TimeHours[i], s.Wse[i]));
                    model.Series.Add(wse);
                }
            }
            model.InvalidatePlot(true);
        }
    }
}
