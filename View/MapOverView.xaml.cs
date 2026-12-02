using BruTile.Predefined;
using HydroExplorer.Helpers;
using HydroExplorer.Utils;
using HydroExplorer.ViewModel.TabItem;
using Mapsui;
using Mapsui.Extensions;
using Mapsui.Layers;
using Mapsui.Nts;
using Mapsui.Nts.Providers.Shapefile;
using Mapsui.Projections;
using Mapsui.Providers;
using Mapsui.Providers.Wms;
using Mapsui.Styles;
using Mapsui.Tiling.Layers;
using Mapsui.UI.Wpf;
using Mapsui.Widgets.InfoWidgets;
using Microsoft.Extensions.DependencyInjection;
using NetTopologySuite.Geometries;
using ProjNet.IO.CoordinateSystems;
using System.IO;
using System.Net.Http;
using System.Security.Policy;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using ProjNet.CoordinateSystems.Transformations;
using GeoAPI.CoordinateSystems;


namespace HydroExplorer.View
{
    public class OverViewLayerData
    {
        public bool IsMapInfoLayer { get; set; }
    }
    public partial class MapOverView : UserControl
    {
        private readonly MapStateService _mapState;
        private readonly MapControl _mapControl;
        private readonly Map _map;

        private string? _pathXS = string.Empty;
        private string? _pathRiver = string.Empty;
        private string? _pathBNDY = string.Empty;
        private string? _pathHdfA = string.Empty;
        private string? _pathHdfB = string.Empty;
        private string? _pathHMS = string.Empty;
        private string? _pathSubBasins = string.Empty;
        private string? _currentProjPath;

        private GageResult? _currentGage;

        private static readonly Color _colorLblBackGround = new(236, 210, 1, 150);
        private static readonly Color _colorBNDY = new(70, 138, 138, 155);
        private static readonly Color _colorBNDYFill = new(153, 157, 23, 100);
        private static readonly Color _colorTxtLBL = new(0, 0, 0, 155);

        private static readonly Color _colorSPZLine = new(255, 255, 255, 155);
        private static readonly Color _colorSPZFill = new(125, 125, 125, 25);

        private CancellationTokenSource? _resetMapCts;
        private string? _lastPublishedProjPath;

        public MapOverView()
        {
            InitializeComponent();


            _mapState = App.ServiceProvider.GetRequiredService<MapStateService>();

            _mapControl = new Mapsui.UI.Wpf.MapControl
            {
                Background = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(71, 71, 73))
            };

            _map = new Map { CRS = "EPSG:3857" };

            // Texas center, reasonable zoom
            var (cx, cy) = SphericalMercator.FromLonLat(-99.0, 31.0);
            _map.Navigator.CenterOnAndZoomTo(new MPoint(cx, cy), 4000);


            AppDomain.CurrentDomain.FirstChanceException += (s, e) =>
            {
                if (e.Exception is IOException && e.Exception.Source is "System.Net.Sockets" or "System.Net.Security")
                    return;
            };

            _mapControl.Map = _map;
            _map.Widgets.Clear();

            Content = _mapControl;

            Loaded += async (s, e) => { await ResetMapOverview(); };

            EventBus.ProjPathChanged += async path =>
            {
                await Dispatcher.InvokeAsync(async () =>
                {
                    try { await ResetMapOverview(path); }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"ResetMap error: {ex.Message}"); }
                });
            };

            // The HUC outline is a Calibration-tab layer: show it there (zoomed out to fit
            // it), hide it and return to the project extent on the other tabs.
            EventBus.TopTabChanged += tab => Dispatcher.InvokeAsync(async () => await ApplyHucVisibilityAsync(tab));

            EventBus.GageDataReady += gage =>
            {
                Dispatcher.Invoke(() =>
                {
                    _currentGage = gage;
                    AddLayerGage();
                    _mapControl.Refresh();
                });
            };
        }


        private static BruTile.ITileSource? _tileSource;

        public async Task ResetMapOverview(string projPath = "")
        {
            _resetMapCts?.Cancel();
            _resetMapCts?.Dispose();
            _resetMapCts = new CancellationTokenSource();
            var token = _resetMapCts.Token;

            await Dispatcher.InvokeAsync(() => _mapControl.Opacity = 0);
            token.ThrowIfCancellationRequested();

            await BuildPaths(projPath);

            try
            {
                var settingsRepo = App.ServiceProvider.GetRequiredService<IUserSettingsRepo>();
                string projKey = PathHelpers.NormalizeProjKey(_currentProjPath ?? string.Empty);

                await GeometryExportCoordinator.ExportShpBndyAsync(
                    settingsRepo, projKey, _pathSubBasins, _pathBNDY, _pathXS, _pathHdfA, _pathHdfB);

                EventBus.PublishGeometryPathsResolved(
                    pathSubBasins: _pathSubBasins ?? string.Empty,
                    pathXS: _pathXS ?? string.Empty,
                    pathRiver: _pathRiver ?? string.Empty,
                    pathBNDY: _pathBNDY ?? string.Empty
                );
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"ResetMap pre-extent-check error: {ex.Message}");
            }

            string resolvedProjPath = !string.IsNullOrEmpty(projPath) ? projPath : (_lastPublishedProjPath ?? string.Empty);

            bool sameProject = !string.IsNullOrEmpty(_currentProjPath) &&
                string.Equals(_currentProjPath, resolvedProjPath, StringComparison.OrdinalIgnoreCase);

            if (sameProject)
            {
                await FetchAndAddGageLayer();
                return;
            }

            _currentProjPath = resolvedProjPath;

            await Dispatcher.InvokeAsync(() => _mapControl.Opacity = 0);

            _map.Layers.Clear();

            // Built once and reused: creating the source on every project switch
            // was a measurable part of the delay.
            _tileSource ??= KnownTileSources.Create(
                KnownTileSource.EsriWorldDarkGrayBase,
                apiKey: null,
                persistentCache: new BruTile.Cache.FileCache(
                    Path.Combine(Path.GetTempPath(), "HydroExplorer", "TileCache"),
            "png"));

            _map.Layers.Add(new TileLayer(_tileSource));

            try
            {
                await AddLayerShpTXCnty();
                await AddLayerShpTXProjects();
                await AddLayerShpBndy();
                await InitView();

                await FetchAndAddGageLayer();

                await Dispatcher.InvokeAsync(() => _mapControl.Refresh());
            }
            catch (OperationCanceledException)
            {
                System.Diagnostics.Debug.WriteLine("ResetMap cancelled.");
                return;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"ResetMap error: {ex.Message}");
            }

            await Dispatcher.InvokeAsync(() => _mapControl.Refresh());
            await WaitForTilesAsync(token);

            await Dispatcher.InvokeAsync(() =>
            {
                _mapControl.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(300)));
            });
        }


        private async Task WaitForTilesAsync(CancellationToken token)
        {
            var tcs = new TaskCompletionSource<bool>();

            void OnMapDataChanged(object? sender, EventArgs e)
            {
                var tileLayer = _map.Layers.OfType<TileLayer>().FirstOrDefault();
                if (tileLayer?.Extent != null)
                    tcs.TrySetResult(true);
            }

            _map.DataChanged += OnMapDataChanged;

            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

                await tcs.Task.WaitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) { }
            finally
            {
                _map.DataChanged -= OnMapDataChanged;
            }
        }


        public static double[] ReprojectHelper(string _path)
        {
            var shapeFileProvider = new ShapeFile(_path, true);
            string? tmpcrs = shapeFileProvider.CRS;

            string srcWkt = File.ReadAllText(Path.ChangeExtension(_path, ".prj"));

            // Built-in WGS84 target: no epsg.io round trip (which blocked, and threw offline).
            var srcCs = new ProjNet.CoordinateSystems.CoordinateSystemFactory().CreateFromWkt(srcWkt);
            var transform = new ProjNet.CoordinateSystems.Transformations.CoordinateTransformationFactory()
                .CreateFromCoordinateSystems(srcCs, ProjNet.CoordinateSystems.GeographicCoordinateSystem.WGS84);

            if (shapeFileProvider.GetExtent() is MRect extent)
            {
                double xx = (extent.MaxX + extent.MinX) / 2;
                double yy = (extent.MaxY + extent.MinY) / 2;

                return transform.MathTransform.Transform([xx, yy]);
            }
            return [];
        }


        private async Task InitView()
        {
            if (Path.Exists(_pathBNDY))
            {

                var shapeFileProvider = new ShapeFile(_pathBNDY, true);

                double[] zoomToCoords = ReprojectHelper(_pathBNDY);


                await Application.Current.Dispatcher.InvokeAsync(() => { },
                    System.Windows.Threading.DispatcherPriority.Loaded);

                var (x, y) = SphericalMercator.FromLonLat(zoomToCoords[0], zoomToCoords[1]);

                _map.Navigator.CenterOn(x, y);
                _map.Navigator.ZoomTo(350);
                return;
            }


            else if (Path.Exists(_pathRiver))
            {

                var shapeFileProvider = new ShapeFile(_pathRiver, true);

                double[] zoomToCoords = ReprojectHelper(_pathRiver);


                await Application.Current.Dispatcher.InvokeAsync(() => { },
                    System.Windows.Threading.DispatcherPriority.Loaded);

                var (x, y) = SphericalMercator.FromLonLat(zoomToCoords[0], zoomToCoords[1]);

                _map.Navigator.CenterOn(x, y);
                _map.Navigator.ZoomTo(350);
                return;
            }

            await Application.Current.Dispatcher.InvokeAsync(() => { },
                System.Windows.Threading.DispatcherPriority.Loaded);

            var (defaultX, defaultY) = SphericalMercator.FromLonLat(-99.0, 31.0);
            _map.Navigator.CenterOnAndZoomTo(new MPoint(defaultX, defaultY), 4000);
        }


        private static void UtilInfo(Map map)
        {
            var wList = map.Widgets.ToList();
            var widG = wList.ElementAt(2);
            var infoText = ((Mapsui.Widgets.BoxWidgets.TextBoxWidget)widG).Text;

            if (!string.IsNullOrEmpty(infoText))
            {
                char sep = '|';
                List<string> valueList = [.. infoText.Split(sep)];

                string rawRiver = valueList.Where(x => x.Contains("River")).ElementAt(0);
                string valRiver = rawRiver.Split(':').ElementAt(1);
                System.Diagnostics.Debug.WriteLine($"RIVER: {valRiver}");

                string rawReach = valueList.Where(x => x.Contains("Reach")).ElementAt(0);
                string valReach = rawReach.Split(':').ElementAt(1);
                System.Diagnostics.Debug.WriteLine($"REACH: {valReach}");

                string rawRiverStati = valueList.Where(x => x.Contains("RiverStati")).ElementAt(0);
                string valRiverStati = rawRiverStati.Split(':').ElementAt(1);
                System.Diagnostics.Debug.WriteLine($"STA: {valRiverStati} \n");

                UtilInfoTextBox(valRiverStati);
            }
            else
            {
                System.Diagnostics.Debug.WriteLine("END UtilInfo!! \n");
            }
        }


        private static void UtilInfoTextBox(string infoText)
        {
            System.Diagnostics.Debug.WriteLine($"infoText: {infoText} \n");
        }


        private Task AddLayerShpTXProjects()
        {
            string shapefilePathTXProjs = Path.Combine(AppContext.BaseDirectory, "SHP", "TX_PROJS.shp");
            var shapeFileSource = new ShapeFile(shapefilePathTXProjs, true);

            var shapefileLayer = new Layer("TX_PROJS")
            {
                Name = "TX_PROJS",
                DataSource = shapeFileSource,
                Tag = new OverViewLayerData { IsMapInfoLayer = true },
                Style = new StyleCollection
                {
                    Styles =
                        {
                            new SymbolStyle
                            {
                                Fill = new Brush(Color.Red),
                                Outline = new Pen(Color.Black, 1),
                                SymbolScale = 0.2
                            },
                            new LabelStyle
                            {
                                LabelColumn = "projname",
                                ForeColor = Color.Black,
                                BackColor = new Brush(_colorLblBackGround),
                                CornerRounding = 3,
                                Font = new Font { FontFamily = "Eras", Size = 10 , Bold = true},
                                HorizontalAlignment = LabelStyle.HorizontalAlignmentEnum.Center,
                                VerticalAlignment = LabelStyle.VerticalAlignmentEnum.Bottom,
                                MaxVisible = 100,
                                Offset = new Offset { Y = -5 }
                            }
                        }
                }
            };
            _map.Layers.Add(new RasterizingTileLayer(shapefileLayer));
            return Task.CompletedTask;
        }


        private Task AddLayerShpTXCnty()
        {

            string shapefilePathTXCnty = Path.Combine(AppContext.BaseDirectory, "SHP", "TX_CNTY.shp");

            if (!Path.Exists(shapefilePathTXCnty)) return Task.CompletedTask;

            var shapeFileSource = new ShapeFile(shapefilePathTXCnty);

            var shapefileLayer = new Layer("TX_CNTY")
            {
                Name = "TX_CNTY",
                DataSource = shapeFileSource,
                Tag = new OverViewLayerData { IsMapInfoLayer = true },
                Style = new StyleCollection
                {
                    Styles =
                        {
                            new VectorStyle
                            {
                                Fill = new Brush(Color.Transparent),
                                Outline = new Pen(Color.Black, 2),
                                Opacity = 0.3f
                            },
                            new LabelStyle
                            {
                                Enabled = true,
                                LabelColumn = "NAME",
                                BackColor = new Brush(Color.Transparent),
                                ForeColor = new Color(_colorTxtLBL),
                                Font = new Font { FontFamily = "Eras", Size = 14 , Bold = true},
                                HorizontalAlignment = LabelStyle.HorizontalAlignmentEnum.Center,
                                VerticalAlignment = LabelStyle.VerticalAlignmentEnum.Center,
                                MaxVisible = 1000,
                            }
                        }
                }
            };
            _map.Layers.Add(new RasterizingTileLayer(shapefileLayer));
            return Task.CompletedTask;
        }


        private Task AddLayerShpBndy()
        {
            if (!Path.Exists(_pathBNDY)) return Task.CompletedTask;


            var shapeFileProvider = new ShapeFile(_pathBNDY) { CRS = "EPSG:4326" };
            var dataSource = new ProjectingProvider(shapeFileProvider) { CRS = "EPSG:3857" };

            var shapefileLayer = new Layer("BNDY")
            {
                Name = "BNDY",
                DataSource = dataSource,
                Tag = new OverViewLayerData { IsMapInfoLayer = true },
                Style = new StyleCollection
                {
                    Styles =
                        {
                            new VectorStyle
                            {
                                Fill = new Brush(_colorBNDYFill),
                                Outline = new Pen(Color.Black, 2),
                            },
                            new VectorStyle
                            {
                                Fill = new Brush(_colorBNDYFill),
                                Outline = new Pen(_colorBNDY, 7),
                            },
                        }
                }
            };
            _map.Layers.Add(new RasterizingTileLayer(shapefileLayer));
            return Task.CompletedTask;
        }


        private static List<string> GetAllLayerNames(Client.WmsServerLayer layer)
        {
            var layerNames = new List<string>();
            if (!string.IsNullOrEmpty(layer.Name))
            {
                layerNames.Add(layer.Name);
            }

            foreach (var childLayer in layer.ChildLayers)
            {
                layerNames.AddRange(GetAllLayerNames(childLayer));
            }
            return layerNames;
        }


        private async Task BuildPaths(string projPathOverride = "")
        {
            string? projPath = string.Empty;

            try
            {
                var settingsRepo = App.ServiceProvider.GetRequiredService<IUserSettingsRepo>();

                var settings = !string.IsNullOrEmpty(projPathOverride)
                    ? await settingsRepo.GetSettingsFresh()
                    : await settingsRepo.GetSettings();

                projPath = !string.IsNullOrEmpty(projPathOverride)
                    ? projPathOverride
                    : settings.ProjPath;

                if (string.IsNullOrEmpty(projPath)) return;

                if (!settings.Projects.TryGetValue(projPath, out var projSettings))
                {
                    System.Diagnostics.Debug.WriteLine($"BuildPaths: no settings found for '{projPath}'.");
                    return;
                }


                // Working-copy staging folder — kept at ProjRoot (client-root
                // level), never inside the model's own directory tree, since
                // that folder is often transmitted whole to an agency for
                // review. HydroExplorer's exported/copied .shp files are its
                // own working copies, not part of the actual deliverable.
                string spatialPath = Path.Combine(projSettings.ProjRoot, "HydroXSpatial");

                if (!Directory.Exists(spatialPath))
                    Directory.CreateDirectory(spatialPath);

                bool needsSave = false;

                // Always compute the conventional target path — used as the
                // export destination this session even if the file doesn't
                // exist yet. Only persist to ProjectSettings once the file is
                // confirmed real, so settings.json never carries a dead path
                // (see earlier fix history).
                string xsPath = Path.Combine(spatialPath, "XS.shp");
                if (string.IsNullOrEmpty(projSettings.SpatialXsPath) && File.Exists(xsPath))
                {
                    projSettings.SpatialXsPath = xsPath;
                    needsSave = true;
                }

                string riverPath = Path.Combine(spatialPath, "River.shp");
                if (string.IsNullOrEmpty(projSettings.SpatialRiverPath) && File.Exists(riverPath))
                {
                    projSettings.SpatialRiverPath = riverPath;
                    needsSave = true;
                }

                string bndyPath = Path.Combine(spatialPath, "BNDY.shp");
                if (string.IsNullOrEmpty(projSettings.SpatialBndyPath) && File.Exists(bndyPath))
                {
                    projSettings.SpatialBndyPath = bndyPath;
                    needsSave = true;
                }


                // Working values for this session — always the conventional
                // path, regardless of whether the file exists yet. Exporters
                // need a real target to write to; only the persisted
                // ProjectSettings fields above stay conditional on existence.
                _pathXS = xsPath;
                _pathRiver = riverPath;
                _pathBNDY = bndyPath;

                if (needsSave)
                    await settingsRepo.SaveSettings(settings);

                _pathHdfA = projSettings.HdfPathA;
                _pathHdfB = projSettings.HdfPathB;
                _pathHMS = projSettings.HmsPath;

                if (string.IsNullOrEmpty(_pathHMS) || !File.Exists(_pathHMS))
                {
                    _pathHMS = settings.Projects
                        .Where(kv => !string.IsNullOrEmpty(kv.Value.ProjRoot)
                            && kv.Value.ProjRoot.Equals(projSettings.ProjRoot, StringComparison.OrdinalIgnoreCase)
                            && !string.IsNullOrEmpty(kv.Value.HmsPath)
                            && File.Exists(kv.Value.HmsPath))
                        .Select(kv => kv.Value.HmsPath)
                        .FirstOrDefault() ?? string.Empty;
                }

                // Only borrow a plan HDF for B when there is no usable A (so exports still
                // have a source), and never save it as the project's plan B: that
                // overwrote a deliberate "None" and made the table show A in the B columns.
                if ((string.IsNullOrEmpty(_pathHdfB) || !File.Exists(_pathHdfB)) &&
                    (string.IsNullOrEmpty(_pathHdfA) || !File.Exists(_pathHdfA)))
                {
                    string projDir = Directory.Exists(projPath)
                        ? projPath
                        : Path.GetDirectoryName(projPath) ?? string.Empty;

                    _pathHdfB = Directory.GetFiles(projDir, "*.hdf")
                        .FirstOrDefault(f => HdfFileRegex().IsMatch(Path.GetFileName(f)))
                        ?? string.Empty;

                }

                if ((string.IsNullOrEmpty(_pathHdfA) || !File.Exists(_pathHdfA)) &&
                    (string.IsNullOrEmpty(_pathHdfB) || !File.Exists(_pathHdfB)))
                    await ValidateProjectFiles(projPath, settings);

                if (!string.IsNullOrEmpty(_pathHMS))
                    EventBus.PublishHmsPathChanged(_pathHMS);

                _pathSubBasins = FindShapefileByName("basin") ?? string.Empty;

                bool canPublish = !string.IsNullOrEmpty(projPath)
                    && ((!string.IsNullOrEmpty(_pathHdfA) && File.Exists(_pathHdfA))
                     || (!string.IsNullOrEmpty(_pathHdfB) && File.Exists(_pathHdfB)));

                // Export needs real HDF data to read from — stays gated.
                if (canPublish)
                {
                    // Export XS.shp/River.shp here, centrally, before anything
                    // downstream (MapView) reads them off disk — replaces the
                    // duplicate export logic that used to live in MapView itself.
                    // BNDY is exported separately in ResetMapOverview, since it
                    // doesn't depend on HDF and must still run for HMS-only
                    // projects even when this canPublish gate is false.
                    await GeometryExportCoordinator.ExportAllAsync(
                        settingsRepo, projPath, _pathHdfA, _pathHdfB, _pathXS, _pathRiver);
                }

                // Publish always fires once per distinct project — even when
                // canPublish is false — so MapView actually finds out a switch
                // happened and clears its stale layers from the prior project
                // (ResetMapView already does _map.Layers.Clear() on receipt).
                // Skipping publish entirely here was the earlier bug: a project
                // with no computed HDF yet just silently kept showing whatever
                // the previous project had loaded.
                if (string.IsNullOrEmpty(projPath)) return;
                if (string.Equals(_lastPublishedProjPath, projPath, StringComparison.OrdinalIgnoreCase)) return;

                _lastPublishedProjPath = projPath;

                _mapState.Publish(new ProjectPaths(
                    ProjPath: projPath,
                    PathXS: _pathXS ?? "",
                    PathRiver: _pathRiver ?? "",
                    PathBNDY: _pathBNDY ?? "",
                    PathHdfA: _pathHdfA ?? "",
                    PathHdfB: _pathHdfB ?? "",
                    PathHMS: _pathHMS ?? "",
                    PathSubBasins: _pathSubBasins ?? ""
                ));

            }
            catch (OperationCanceledException)
            {
                System.Diagnostics.Debug.WriteLine("BuildPaths cancelled.");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"BuildPaths error: {ex.Message}");
            }
        }


        private async Task ValidateProjectFiles(string projPath, UserSettings settings)
        {
            bool hasHdf = (!string.IsNullOrEmpty(_pathHdfA) && File.Exists(_pathHdfA))
                       || (!string.IsNullOrEmpty(_pathHdfB) && File.Exists(_pathHdfB));

            bool hasShp = (!string.IsNullOrEmpty(_pathXS) && File.Exists(_pathXS))
                       || (!string.IsNullOrEmpty(_pathBNDY) && File.Exists(_pathBNDY))
                       || (!string.IsNullOrEmpty(_pathSubBasins) && File.Exists(_pathSubBasins));

            //if (!hasHdf && !hasShp)
            //{
            //    await Application.Current.Dispatcher.InvokeAsync(() =>
            //    {
            //        MessageBox.Show(
            //            "No HDF or shapefile outputs were found for this project.\n\nVerify that HEC-RAS has been run and output files exist in the project directory.",
            //            "No Project Files Found",
            //            MessageBoxButton.OK,
            //            MessageBoxImage.Warning);
            //    });
            //}
        }


        private string? FindShapefileByName(string searchText)
        {
            if (string.IsNullOrEmpty(_pathHMS))
            {
                return null;
            }

            string? dir = Path.GetDirectoryName(_pathHMS);
            if (string.IsNullOrEmpty(dir))
            {
                System.Diagnostics.Debug.WriteLine($"FindShapefileByName: Could not get directory from '{_pathHMS}'.");
                return null;
            }

            string? mapsPath = Directory.EnumerateDirectories(dir, "maps", SearchOption.AllDirectories)
                .FirstOrDefault();

            if (mapsPath == null)
            {
                System.Diagnostics.Debug.WriteLine($"FindShapefileByName: 'maps' folder not found under '{dir}'.");
                return null;
            }

            var match = Directory.GetFiles(mapsPath, "*.shp", SearchOption.AllDirectories)
                .FirstOrDefault(f => Path.GetFileNameWithoutExtension(f)
                    .Contains(searchText, StringComparison.OrdinalIgnoreCase));

            if (match == null)
            {
                return null;
            }

            return Path.GetFullPath(match);
        }


        [GeneratedRegex(@"\.p\d+\.hdf$", RegexOptions.IgnoreCase, "en-US")]
        private static partial Regex HdfFileRegex();


        private async Task FetchAndAddGageLayer()
        {
            try
            {
                var settingsRepo = App.ServiceProvider.GetRequiredService<IUserSettingsRepo>();
                var settings = await settingsRepo.GetSettings();
                if (string.IsNullOrEmpty(settings.ProjPath)) return;

                _currentGage = await USGSReader.GetNearestGageAsync(settings.ProjPath);
                AddLayerGage();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"FetchAndAddGageLayer error: {ex.Message}");
            }
        }


        private void AddLayerGage()
        {
            var existing = _map.Layers.FirstOrDefault(l => l.Name == "USGS_GAGE");
            if (existing != null)
                _map.Layers.Remove(existing);

            if (_currentGage is null) return;

            var (x, y) = SphericalMercator.FromLonLat(_currentGage.Lon, _currentGage.Lat);
            var point = new NetTopologySuite.Geometries.Point(x, y);

            string label = _currentGage.SiteName;

            var feature = new GeometryFeature { Geometry = point };
            feature["label"] = label;

            var gageLayer = new MemoryLayer("USGS_GAGE")
            {
                Name = "USGS_GAGE",
                Features = new[] { feature },
                Style = new StyleCollection
                {
                    Styles =
            {
                new SymbolStyle
                {
                    SymbolType = SymbolType.Triangle,
                    Fill = new Brush(Color.FromArgb(255, 30, 144, 255)),
                    Outline = new Pen(Color.Black, 1),
                    SymbolScale = 0.4
                },
            }
                }
            };

            _map.Layers.Add(gageLayer);
            _ = AddLayerHucAsync();
        }


        // ── USGS HUC8 outline (Calibration tab) ──────────────────────────────

        private const string HucLayerName = "USGS_HUC";
        private static readonly HttpClient _hucHttp = new() { Timeout = TimeSpan.FromSeconds(20) };
        private static readonly Dictionary<string, List<IFeature>> _hucCache = new(StringComparer.Ordinal);
        private MRect? _hucExtent;

        /// <summary>Adds the USGS 8-digit HUC polygon matching the gage's HUC code.</summary>
        private async Task AddLayerHucAsync()
        {
            try
            {
                var existing = _map.Layers.FirstOrDefault(l => l.Name == HucLayerName);
                if (existing != null) _map.Layers.Remove(existing);
                _hucExtent = null;

                string huc = new string((_currentGage?.HucCode ?? string.Empty).Where(char.IsDigit).ToArray());
                if (huc.Length < 8) return;
                huc = huc[..8];

                if (!_hucCache.TryGetValue(huc, out var features))
                {
                    features = await FetchHucFeaturesAsync(huc);
                    if (features.Count > 0) _hucCache[huc] = features;
                }
                if (features.Count == 0) return;

                // The gage / project may have changed while the request was running.
                string current = new string((_currentGage?.HucCode ?? string.Empty).Where(char.IsDigit).ToArray());
                if (!current.StartsWith(huc, StringComparison.Ordinal)) return;

                MRect? extent = null;
                foreach (var f in features)
                    if (f.Extent is { } e) extent = extent == null ? e : extent.Join(e);
                _hucExtent = extent;

                var layer = new MemoryLayer(HucLayerName)
                {
                    Name = HucLayerName,
                    Features = features,
                    Enabled = TabControlViewModel.CurrentTopTab == "Calibration",
                    Style = new StyleCollection
                    {
                        Styles =
                        {
                            new VectorStyle
                            {
                                Fill = new Brush(Color.FromArgb(25, 30, 144, 255)),
                                Outline = new Pen(Color.FromArgb(255, 30, 144, 255), 2),
                            },
                        }
                    }
                };

                // Under the project boundary and gage, above the base map.
                _map.Layers.Insert(1, layer);
                _mapControl.Refresh();

                if (layer.Enabled) ZoomToHuc();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"AddLayerHucAsync error: {ex.Message}");
            }
        }

        private static async Task<List<IFeature>> FetchHucFeaturesAsync(string huc8)
        {
            var result = new List<IFeature>();
            string url = "https://hydro.nationalmap.gov/arcgis/rest/services/wbd/MapServer/4/query" +
                         $"?where=huc8%3D%27{huc8}%27&outFields=huc8,name&outSR=4326&f=geojson";

            using var doc = JsonDocument.Parse(await _hucHttp.GetStringAsync(url));
            if (!doc.RootElement.TryGetProperty("features", out var feats)) return result;

            foreach (var feat in feats.EnumerateArray())
            {
                if (!feat.TryGetProperty("geometry", out var geom) || geom.ValueKind != JsonValueKind.Object) continue;
                string type = geom.GetProperty("type").GetString() ?? string.Empty;
                var coords = geom.GetProperty("coordinates");

                var polygons = new List<Polygon>();
                if (type == "Polygon") polygons.Add(ReadPolygon(coords));
                else if (type == "MultiPolygon") foreach (var p in coords.EnumerateArray()) polygons.Add(ReadPolygon(p));

                foreach (var poly in polygons)
                    result.Add(new GeometryFeature { Geometry = poly });
            }
            return result;
        }

        private static Polygon ReadPolygon(JsonElement rings)
        {
            LinearRing ReadRing(JsonElement ring) => new(ring.EnumerateArray()
                .Select(pt =>
                {
                    var (x, y) = SphericalMercator.FromLonLat(pt[0].GetDouble(), pt[1].GetDouble());
                    return new Coordinate(x, y);
                }).ToArray());

            var all = rings.EnumerateArray().Select(ReadRing).ToList();
            return new Polygon(all[0], all.Skip(1).ToArray());
        }

        private void ZoomToHuc()
        {
            if (_hucExtent is not { } e) return;
            _map.Navigator.ZoomToBox(e.Grow(e.Width * 0.05, e.Height * 0.05));
        }

        private async Task ApplyHucVisibilityAsync(string tab)
        {
            bool onCalibration = tab == "Calibration";
            var layer = _map.Layers.FirstOrDefault(l => l.Name == HucLayerName);
            if (layer != null) layer.Enabled = onCalibration;

            if (onCalibration) ZoomToHuc();
            else if (_hucExtent != null) await InitView();

            _mapControl.Refresh();
        }

    }

}