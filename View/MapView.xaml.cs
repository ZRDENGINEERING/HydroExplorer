using BruTile.Predefined;
using HydroExplorer.Helpers;
using HydroExplorer.Utils;
using HydroExplorer.ViewModel;
using Mapsui;
using Mapsui.Extensions;
using Mapsui.Layers;
using Mapsui.Nts;
using Mapsui.Nts.Providers.Shapefile;
using Mapsui.Nts.Widgets;
using Mapsui.Projections;
using Mapsui.Providers;
using Mapsui.Providers.Wms;
using Mapsui.Styles;
using Mapsui.Tiling.Layers;
using Mapsui.UI.Wpf;
using Mapsui.Widgets.InfoWidgets;
using Microsoft.Extensions.DependencyInjection;
using PureHDF;
using PureHDF.VOL.Native;
using ProjNet.CoordinateSystems.Transformations;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;


namespace HydroExplorer.View
{
    public partial class MapView : UserControl
    {
        private readonly MapStateService _mapState;
        private readonly IUserSettingsRepo _settingsRepo;
        public readonly EditingWidget? _editingWidget;
        private readonly MapControl _mapControl;
        private readonly Map _map;

        private string? _PathRiver = string.Empty;
        private string? _pathXS = string.Empty;
        private string? _pathHdfA = string.Empty;
        private string? _pathHdfB = string.Empty;
        private string? _pathBNDY = string.Empty;
        private string? _pathHMS = string.Empty;
        private string? _pathSubBasins = string.Empty;
        private string? _currentProjPath;

        // Last map view (centre + resolution) per project, so picking a project
        // from the Projects list brings back where you were instead of re-zooming
        // to its boundary. _viewProjKey is the project whose view is on screen
        // (null while a project is loading, so a half-loaded view is never saved).
        private readonly Dictionary<string, (double X, double Y, double Res)> _savedViews =
            new(StringComparer.OrdinalIgnoreCase);
        private string? _viewProjKey;
        private int _projChangeSeq;
        private string? _loadingProjKey;

        private string ResolveProjKey(string projPath)
        {
            string p = !string.IsNullOrEmpty(projPath) ? projPath
                     : _mapState.CurrentPaths?.ProjPath ?? _currentProjPath ?? string.Empty;
            if (string.IsNullOrEmpty(p)) return string.Empty;
            try { return PathHelpers.NormalizeProjKey(p); } catch { return p; }
        }

        private void SaveCurrentView(bool flushNow = false)
        {
            if (string.IsNullOrEmpty(_viewProjKey)) return;
            var vp = _map.Navigator.Viewport;
            if (vp.Width <= 0 || vp.Height <= 0 || vp.Resolution <= 0) return;
            var view = (vp.CenterX, vp.CenterY, vp.Resolution);
            _savedViews[_viewProjKey] = view;
            SchedulePersistView(_viewProjKey, view, flushNow);
        }

        private CancellationTokenSource? _persistViewCts;

        // Writes the view into the project's json after the map has been still
        // for a moment (or immediately when leaving a project).
        private void SchedulePersistView(string key, (double X, double Y, double Res) view, bool flushNow)
        {
            _persistViewCts?.Cancel();
            _persistViewCts = new CancellationTokenSource();
            var token = _persistViewCts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    if (!flushNow) await Task.Delay(1500, token);
                    token.ThrowIfCancellationRequested();
                    await _settingsRepo.UpdateSettings(settings =>
                    {
                        var proj = FindProjectSettings(settings, key);
                        if (proj == null) return;
                        proj.MapView = new SavedMapView { CenterX = view.X, CenterY = view.Y, Resolution = view.Res };
                    });
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Persist map view error: {ex.Message}");
                }
            });
        }

        private static ProjectSettings? FindProjectSettings(UserSettings settings, string key)
        {
            if (settings.Projects.TryGetValue(key, out var p)) return p;
            foreach (var kv in settings.Projects)
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(PathHelpers.NormalizeProjKey(kv.Key), key, StringComparison.OrdinalIgnoreCase))
                    return kv.Value;
            return null;
        }

        private async Task LoadSavedViewAsync(string key)
        {
            if (key.Length == 0 || _savedViews.ContainsKey(key)) return;
            try
            {
                var settings = await _settingsRepo.GetSettings();
                if (FindProjectSettings(settings, key)?.MapView is { Resolution: > 0 } m)
                    _savedViews[key] = (m.CenterX, m.CenterY, m.Resolution);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Load saved map view error: {ex.Message}");
            }
        }

        private GageResult? _currentGage;

        private static readonly Color _colorLblBackGround = new(236, 210, 1, 150);
        private static readonly Color _lblBackGroundColor = new(236, 210, 1, 150);
        private static readonly Color _vecCLColor = new(70, 0, 0, 255);
        private static readonly Color _vecBNDYColor = new(70, 138, 138, 255);
        private static readonly Color _vecBNDYFill = new(128, 128, 128, 0);
        private static readonly Color _txtLBLColor = new(0, 0, 0, 155);

        private static readonly string _tileCachePath = Path.Combine(
            Path.GetTempPath(), "HydroExplorer", "TileCache");

        private readonly SelectionViewModel _selectionVm;
        private readonly Lines2DViewModel _lines2D;
        private string? _lines2DSrcWkt;
        private readonly WritableLayer _highlightLayer;
        private CancellationTokenSource? _resetMapCts;
        private bool _initialLoadDone;

        // ── User geometry overlay (Geometry tab > Active Paths) ──────────────
        private List<string> _userGeomPaths = [];
        private int _userGeomVersion;
        private int? _userGeomFallbackEpsg;

        // ── Live refresh (plan change / recompute) ──────────────────────────
        private readonly PlotViewModel _plotVm;
        private readonly HdfFileMonitor _hdfMonitor;
        private CancellationTokenSource? _xsRefreshCts;

        // ── Cross-section lookups (rebuilt with the XS layer) ───────────────
        // Kept in map (EPSG:3857) coordinates so selection, zoom, and the
        // "visible on map" table filter never have to re-read the shapefile.
        private sealed record XsItem(
            string Rs,
            string Key,
            NetTopologySuite.Geometries.LineString Geom,
            NetTopologySuite.Geometries.Envelope Env);

        private readonly List<XsItem> _xsItems = [];

        // ── Visible-station publishing (drives the table filter) ────────────
        private readonly System.Windows.Threading.DispatcherTimer _viewportTimer;
        private (double X, double Y, double Res, double W, double H) _lastViewport;
        private bool _visibleDirty = true;

        // ── Map click selection ─────────────────────────────────────────────
        private System.Windows.Point? _mouseDownPos;

        // Label offset is in screen pixels; flip to +1 if labels land on the
        // wrong side of a vertical cross section.
        private const double LabelOffsetYSign = -1;


        public MapView()
        {
            InitializeComponent();

            _mapState = App.ServiceProvider.GetRequiredService<MapStateService>();
            _settingsRepo = App.ServiceProvider.GetRequiredService<IUserSettingsRepo>();

            _mapControl = new Mapsui.UI.Wpf.MapControl
            {
                Background = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(71, 71, 73)),
                Opacity = 0
            };

            _map = new Map { CRS = "EPSG:3857" };

            LoggingWidget.ShowLoggingInMap = Mapsui.Widgets.ActiveMode.No;

            var (cx, cy) = SphericalMercator.FromLonLat(-99.0, 31.0);
            _map.Navigator.CenterOnAndZoomTo(new MPoint(cx, cy), 3000);


            _highlightLayer = new WritableLayer
            {
                Name = "Highlight",
                Style = new VectorStyle
                {
                    Outline = new Pen(Color.LightYellow, 2),
                    Opacity = 0.1f,
                    Fill = null
                }
            };
            _map.Layers.Add(_highlightLayer);

            _selectionVm = App.ServiceProvider.GetRequiredService<SelectionViewModel>();
            _selectionVm.PropertyChanged += OnSelectionChanged;

            // 2D RAS tab: checked profile/reference lines are drawn on the map.
            _lines2D = App.ServiceProvider.GetRequiredService<Lines2DViewModel>();
            _lines2D.SelectionChanged += () => Dispatcher.InvokeAsync(RefreshLines2DLayer);
            _lines2D.LinesLoaded += () =>
            {
                _lines2DSrcWkt = null; // lines changed; wait for the new plan's projection
                Dispatcher.InvokeAsync(RefreshLines2DLayer);
            };

            _mapControl.Map = _map;
            _map.Widgets.Clear();
            Content = _mapControl;

            _plotVm = App.ServiceProvider.GetRequiredService<PlotViewModel>();
            _plotVm.PropertyChanged += OnPlotVmPropertyChanged;

            _hdfMonitor = App.ServiceProvider.GetRequiredService<HdfFileMonitor>();
            _hdfMonitor.FileChanged += OnHdfFileChanged;

            // Click (not drag) on a cross section selects it.
            _mapControl.PreviewMouseLeftButtonDown += (s, e) => _mouseDownPos = e.GetPosition(_mapControl);
            _mapControl.PreviewMouseLeftButtonUp += OnMapMouseUp;
            _mapControl.PreviewKeyDown += (s, e) =>
            {
                if (e.Key == System.Windows.Input.Key.Escape) ClearSelection();
            };

            // Poll the viewport (cheap: 5 doubles) rather than depend on a
            // Mapsui event, and only while the map is actually on screen.
            _viewportTimer = new System.Windows.Threading.DispatcherTimer(
                System.Windows.Threading.DispatcherPriority.Background)
            { Interval = TimeSpan.FromMilliseconds(200) };
            _viewportTimer.Tick += (_, _) => CheckViewport();
            IsVisibleChanged += (_, e) =>
            {
                if ((bool)e.NewValue) _viewportTimer.Start(); else _viewportTimer.Stop();
            };

            // This view is created once and re-hosted each time the 1D RAS tab is
            // shown (see TabMainView), so Loaded fires on every return. Only do the
            // initial build the first time.
            Loaded += async (s, e) =>
            {
                if (IsVisible) _viewportTimer.Start();

                if (_initialLoadDone) return;
                _initialLoadDone = true;

                if (_mapState.CurrentPaths == null)
                    await ResetMapView();
            };

            EventBus.ProjPathChanged += async path =>
            {
                // A newer project pick makes any older, still-waiting fallback obsolete.
                int seq = Interlocked.Increment(ref _projChangeSeq);

                // Switching to a different project: its file paths arrive a moment
                // later via PathsReady, which does the real reset. Resetting now would
                // only redraw with the previous project's paths and get cancelled.
                // Fall back to resetting here if PathsReady never comes.
                bool sameProject = string.Equals(ResolveProjKey(path), ResolveProjKey(_currentProjPath ?? string.Empty),
                                                 StringComparison.OrdinalIgnoreCase);

                // Re-selecting the project that is already on the map: nothing about it
                // changed, so keep the map (and its zoom) and just refresh the cross
                // sections. Shift-click in the Projects list forces a full rebuild.
                if (sameProject && !EventBus.ForceMapRebuild && _viewProjKey != null &&
                    _map.Layers.FindLayer("XS").Any())
                {
                    _ = RefreshXsLayerAsync();
                    return;
                }

                if (!sameProject)
                {
                    string target = ResolveProjKey(path);
                    await Task.Delay(3000);
                    if (seq != Volatile.Read(ref _projChangeSeq))
                        return;   // superseded by a later pick - resetting now would show the OLD project
                    if (string.Equals(ResolveProjKey(_currentProjPath ?? string.Empty), target,
                                      StringComparison.OrdinalIgnoreCase))
                        return;   // PathsReady handled it
                }

                await Dispatcher.InvokeAsync(async () =>
                {
                    try { await ResetMapView(path); }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"ResetMap error: {ex.Message}"); }
                });
            };

            EventBus.UserGeometryChanged += path =>
            {
                Dispatcher.InvokeAsync(async () =>
                {
                    // Files were added or removed: re-read the project's list. 'path' holds
                    // the file(s) just picked ('|'-separated), so only those can pop an error.
                    await LoadUserGeometrySettingsAsync();
                    await AddLayerUserGeometryAsync(notifyUser: true, justPicked: path);
                    KeepHighlightOnTop();
                    _mapControl.Refresh();
                });
            };

            EventBus.GageDataReady += gage =>
            {
                Dispatcher.Invoke(() =>
                {
                    _currentGage = gage;
                    AddLayerGage();
                    _mapControl.Refresh();
                });
            };

            // Plan A drives which plan's 2D results (if any) are shown — refresh
            // independently of a full ResetMapView so switching plans updates it.
            EventBus.HdfPathChanged += (hdfPathA, hdfPathB) =>
            {
                Dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        _pathHdfA = hdfPathA;
                        _hdfMonitor.Watch(hdfPathA); // so a recompute refreshes the 2D layer
                        await UpdateLayer2DResults(hdfPathA);
                        _mapControl.Refresh();
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"MapView 2D layer refresh error:\n{ex}");
                    }
                });
            };

            // No Unloaded unsubscribe: the view lives for the whole app session
            // (leaving the tab is not the end of its life), and keeps listening so
            // the map is already current when the tab is shown again.

            _mapState.PathsReady += OnPathsReady;
            if (_mapState.CurrentPaths != null)
            {
                OnPathsReady(_mapState.CurrentPaths);
            }
        }


        private void OnPathsReady(ProjectPaths paths)
        {

            if (paths.ProjPath == _currentProjPath)
            {
                return;
            }

            _currentProjPath = paths.ProjPath;


            Application.Current.Dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    if (!IsLoaded)
                    {
                        var tcs = new TaskCompletionSource<bool>();
                        void OnLoaded(object s, RoutedEventArgs e) { tcs.TrySetResult(true); }
                        Loaded += OnLoaded;
                        await tcs.Task;
                        Loaded -= OnLoaded;
                    }

                    _pathXS = paths.PathXS;

                    _mapState.CurrentXsPath = _pathXS;


                    _PathRiver = paths.PathRiver;
                    _pathBNDY = paths.PathBNDY;
                    _pathHdfA = paths.PathHdfA;
                    _pathHdfB = paths.PathHdfB;
                    _hdfMonitor.Watch(_pathHdfA);
                    _pathHMS = paths.PathHMS;
                    _pathSubBasins = paths.PathSubBasins;

                    await ResetMapView(paths.ProjPath);
                    await InitView();

                    _ = ExportAndReloadCLAsync(_resetMapCts?.Token ?? CancellationToken.None);
                }
                catch (OperationCanceledException)
                {
                    System.Diagnostics.Debug.WriteLine("MapView.OnPathsReady: cancelled.");
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"MapView.OnPathsReady error: {ex.Message}");
                }
            });
        }


        private static BruTile.ITileSource? _tileSource;

        public async Task ResetMapView(string projPath = "")
        {
            _resetMapCts?.Cancel();
            _resetMapCts?.Dispose();
            _resetMapCts = new CancellationTokenSource();
            var token = _resetMapCts.Token;

            // Remember where the project being left was looking, then stop
            // saving until the next project's view is in place.
            SaveCurrentView(flushNow: true);
            _viewProjKey = null;
            _loadingProjKey = ResolveProjKey(projPath);

            await Dispatcher.InvokeAsync(() => _mapControl.Opacity = 0);
            token.ThrowIfCancellationRequested();

            _map.Layers.Clear();
            _map.Layers.Add(CreateDarkBackdropLayer());

            // Built once and reused: creating the source on every project switch
            // was a measurable part of the delay.
            _tileSource ??= KnownTileSources.Create(
                KnownTileSource.BingHybrid,
                apiKey: null,
                persistentCache: new BruTile.Cache.FileCache(_tileCachePath, "png"));

            var lyr_bing = new TileLayer(_tileSource) { Opacity = 0 };
            _map.Layers.Add(lyr_bing);

            try
            {
                await AddLayerShpTXCnty();
                await AddLayerShpBndy();
                await AddLayerShpProjects();

                var plotVm = App.ServiceProvider.GetRequiredService<PlotViewModel>();

                // The table loads first; make sure its data is in before drawing the XS
                // layer (otherwise this would draw the previous project's cross sections).
                await Task.WhenAny(plotVm.DataLoadTask, Task.Delay(5000, token));
                token.ThrowIfCancellationRequested();

                if (plotVm.WselData != null)
                    await AddLayerShpXS(plotVm.WselData);
                else
                    System.Diagnostics.Debug.WriteLine("ResetMapView: WselData null — skipping XS layer.");

                await AddLayerShpRiver();

                await LoadUserGeometrySettingsAsync();
                await AddLayerUserGeometryAsync(notifyUser: false);

                // Isolated from the rest of map setup: a failure reading 2D
                // results (untested against real files as of this patch) must
                // never take down tiles/XS/river/gage rendering with it.
                try
                {
                    await UpdateLayer2DResults(_pathHdfA);
                }
                catch (Exception ex2d)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"UpdateLayer2DResults (ResetMapView) failed — leaving map otherwise intact:\n{ex2d}");
                }

                AddLayerGage();
                _map.Layers.Add(_highlightLayer);

                await InitView();
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"ResetMap error: {ex.Message}");
                // The map was hidden at the start of the reset; don't leave it that way.
                await Dispatcher.InvokeAsync(() => _mapControl.Opacity = 1);
                return;
            }

            await Dispatcher.InvokeAsync(() => _mapControl.Refresh());
            // Tiles stream in on their own; the map-level fade below hides the pop-in,
            // so don't hold the reveal for them (each wait could burn up to 800 ms).
            await FadeInTileLayerAsync(token);

            await Dispatcher.InvokeAsync(() =>
            {
                var anim = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(300));
                anim.Completed += (_, _) => EventBus.PublishMapOverViewReady();
                _mapControl.BeginAnimation(OpacityProperty, anim);
            });

            _ = ExportAndReloadCLAsync(_resetMapCts.Token);
        }


        private async Task InitView()
        {
            await WaitForStableSizeAsync();
            await WaitForViewportAsync();
            await LoadSavedViewAsync(_loadingProjKey ?? string.Empty);

            await Dispatcher.InvokeAsync(() =>
            {
                string key = _loadingProjKey ?? string.Empty;
                var vp0 = _map.Navigator.Viewport;
                if (key.Length > 0 && _savedViews.TryGetValue(key, out var saved))
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[InitView] key='{key}' RESTORING saved view x={saved.X:F0} y={saved.Y:F0} res={saved.Res:F2} (viewport {vp0.Width:F0}x{vp0.Height:F0})");
                    _map.Navigator.CenterOnAndZoomTo(new MPoint(saved.X, saved.Y), saved.Res);
                    _viewProjKey = key;
                    _mapControl.Refresh();
                    LogViewportLater("restored");
                    return;
                }

                _viewProjKey = key.Length > 0 ? key : null;

                // Fit the project's real extent (boundary, else cross sections, else
                // river) instead of centring at a fixed scale; try each in turn so one
                // unreadable file can't leave the map unzoomed.
                MRect? box = null;
                foreach (var candidate in new[] { _pathBNDY, _pathXS, _PathRiver })
                {
                    box = TryGetExtentMercator(candidate);
                    if (box != null) break;
                }

                if (box == null)
                {
                    var (cx, cy) = SphericalMercator.FromLonLat(-99.0, 31.0);
                    _map.Navigator.CenterOnAndZoomTo(new MPoint(cx, cy), 3000);
                }
                else if (box.Width <= 0 || box.Height <= 0)
                {
                    _map.Navigator.CenterOnAndZoomTo(box.Centroid, 350);
                }
                else
                {
                    _map.Navigator.ZoomToBox(box);
                }

                System.Diagnostics.Debug.WriteLine(
                    $"[InitView] key='{key}' fit extent={(box == null ? "none (default)" : box.ToString())} " +
                    $"bndy='{_pathBNDY}' exists={File.Exists(_pathBNDY)} (viewport {vp0.Width:F0}x{vp0.Height:F0})");
                _mapControl.Refresh();
                LogViewportLater("fitted");
            });
        }

        // Diagnostic: shows whether something moves the view after InitView sets it.
        private void LogViewportLater(string what)
        {
            var vp = _map.Navigator.Viewport;
            System.Diagnostics.Debug.WriteLine(
                $"[InitView] {what}: now x={vp.CenterX:F0} y={vp.CenterY:F0} res={vp.Resolution:F2}");
            _ = Task.Run(async () =>
            {
                await Task.Delay(800);
                await Dispatcher.InvokeAsync(() =>
                {
                    var v = _map.Navigator.Viewport;
                    System.Diagnostics.Debug.WriteLine(
                        $"[InitView] {what}: +800ms x={v.CenterX:F0} y={v.CenterY:F0} res={v.Resolution:F2}");
                });
            });
        }

        /// <summary>
        /// Extent of a shapefile in Web Mercator (padded 10%), or null if it can't be
        /// read. Uses the shapefile's own .prj and a built-in WGS84 target, so no
        /// network call - the old route fetched WKT from epsg.io and, offline, threw
        /// and left the map unzoomed.
        /// </summary>
        private static MRect? TryGetExtentMercator(string? shpPath)
        {
            try
            {
                if (string.IsNullOrEmpty(shpPath) || !File.Exists(shpPath)) return null;
                string prj = Path.ChangeExtension(shpPath, ".prj");
                if (!File.Exists(prj)) return null;

                var provider = new ShapeFile(shpPath, true);
                MRect? e;
                try { e = provider.GetExtent(); }
                finally { (provider as IDisposable)?.Dispose(); }
                if (e == null) return null;

                var src = new ProjNet.CoordinateSystems.CoordinateSystemFactory()
                    .CreateFromWkt(File.ReadAllText(prj));
                var tf = new CoordinateTransformationFactory().CreateFromCoordinateSystems(
                    src, ProjNet.CoordinateSystems.GeographicCoordinateSystem.WGS84);

                double minX = double.MaxValue, minY = double.MaxValue;
                double maxX = double.MinValue, maxY = double.MinValue;
                foreach (var (px, py) in new[] { (e.MinX, e.MinY), (e.MaxX, e.MinY), (e.MinX, e.MaxY), (e.MaxX, e.MaxY) })
                {
                    var ll = tf.MathTransform.Transform([px, py]);
                    if (double.IsNaN(ll[0]) || double.IsNaN(ll[1]) ||
                        double.IsInfinity(ll[0]) || double.IsInfinity(ll[1])) return null;
                    var (mx, my) = SphericalMercator.FromLonLat(ll[0], ll[1]);
                    minX = Math.Min(minX, mx); maxX = Math.Max(maxX, mx);
                    minY = Math.Min(minY, my); maxY = Math.Max(maxY, my);
                }

                double padX = (maxX - minX) * 0.1, padY = (maxY - minY) * 0.1;
                return new MRect(minX - padX, minY - padY, maxX + padX, maxY + padY);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"TryGetExtentMercator('{shpPath}') failed: {ex.Message}");
                return null;
            }
        }

        // The control can report a size before the map's viewport has it; zooming then
        // silently does nothing. Wait (briefly) until the viewport is real.
        private async Task WaitForViewportAsync()
        {
            for (int i = 0; i < 100; i++)
            {
                var vp = _map.Navigator.Viewport;
                if (vp.Width > 0 && vp.Height > 0) return;
                await Task.Delay(30);
            }
        }


        private Task WaitForStableSizeAsync()
        {
            if (_mapControl.ActualWidth > 0 && _mapControl.ActualHeight > 0)
                return Task.CompletedTask;

            var tcs = new TaskCompletionSource<bool>();

            void OnSizeChanged(object sender, System.Windows.SizeChangedEventArgs e)
            {
                if (_mapControl.ActualWidth > 0 && _mapControl.ActualHeight > 0)
                {
                    _mapControl.SizeChanged -= OnSizeChanged;
                    tcs.TrySetResult(true);
                }
            }

            _mapControl.SizeChanged += OnSizeChanged;
            return tcs.Task;
        }


        private async Task AddLayerShpBndy()
        {
            if (!Path.Exists(_pathBNDY)) return;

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
                            Fill    = new Brush(_vecBNDYFill),
                            Outline = new Pen(_vecBNDYColor, 7),
                        },
                        new VectorStyle
                        {
                            Fill    = new Brush(_vecBNDYFill),
                            Outline = new Pen(Color.Black, 1),
                        },
                    }
                }
            };
            _map.Layers.Add(new RasterizingTileLayer(shapefileLayer));
        }


        private async Task AddLayerShpXS(List<WSELTableOxy> wselData)
        {
            if (!Path.Exists(_pathXS)) return;

            var factory = NetTopologySuite.Geometries.GeometryFactory.Default;

            var wselIndex = new Dictionary<string, WSELTableOxy>(StringComparer.OrdinalIgnoreCase);
            foreach (var w in wselData)
            {
                string key = w.RiverSta?.Trim() ?? string.Empty;
                wselIndex.TryAdd(key, w);
            }

            var lineFeatures = new List<IFeature>();
            var labelFeatures = new List<IFeature>();
            var items = new List<XsItem>();

            using (var reader = new NetTopologySuite.IO.ShapefileDataReader(_pathXS, factory))
            {
                var header = reader.DbaseHeader;
                int staIdx = -1;
                for (int i = 0; i < header.Fields.Length; i++)
                {
                    if (header.Fields[i].Name.Contains("RS", StringComparison.OrdinalIgnoreCase))
                    { staIdx = i + 1; break; }
                }

                while (reader.Read())
                {
                    var geom = reader.Geometry;
                    var rs = staIdx >= 0 ? reader.GetString(staIdx)?.Trim() : null;

                    var coords = geom.Coordinates
                        .Select(c =>
                        {
                            var (px, py) = SphericalMercator.FromLonLat(c.X, c.Y);
                            return new NetTopologySuite.Geometries.Coordinate(px, py);
                        })
                        .ToArray();
                    if (coords.Length < 2) continue;

                    var projectedGeom = factory.CreateLineString(coords);
                    var feature = new GeometryFeature { Geometry = projectedGeom };
                    feature["RS"] = rs;

                    var lineColor = wselIndex.TryGetValue(rs ?? string.Empty, out var match) && match.DELTA > 0
                        ? new Color(220, 50, 50, 255)
                        : new Color(50, 205, 50, 255);

                    feature.Styles.Add(new VectorStyle
                    {
                        Line = new Pen(lineColor, 0),
                        Outline = new Pen(lineColor, 0.5),
                        Fill = null,
                        Opacity = 0.85f
                    });

                    lineFeatures.Add(feature);

                    if (string.IsNullOrEmpty(rs)) continue;

                    items.Add(new XsItem(rs, MapStateService.StationKey(rs), projectedGeom, projectedGeom.EnvelopeInternal));
                    labelFeatures.Add(BuildXsLabelFeature(rs, coords[0], coords[^1]));
                }
            }

            // Update the layers in place when they already exist (plan change /
            // recompute) so the rest of the layer stack, and the view, are untouched.
            var xsLayer = _map.Layers.FindLayer("XS").FirstOrDefault() as WritableLayer;
            if (xsLayer == null)
            {
                xsLayer = new WritableLayer
                {
                    Name = "XS",
                    Tag = new OverViewLayerData { IsMapInfoLayer = true }
                };
                _map.Layers.Add(xsLayer);
            }
            else xsLayer.Clear();

            var labelLayer = _map.Layers.FindLayer("XSLabels").FirstOrDefault() as WritableLayer;
            if (labelLayer == null)
            {
                // Style = null: the layer's default point style is what drew a big
                // white dot at every label position. Labels only.
                labelLayer = new WritableLayer { Name = "XSLabels", Style = null };
                _map.Layers.Add(labelLayer);
            }
            else labelLayer.Clear();

            xsLayer.AddRange(lineFeatures);
            labelLayer.AddRange(labelFeatures);
            xsLayer.DataHasChanged();
            labelLayer.DataHasChanged();

            _xsItems.Clear();
            _xsItems.AddRange(items);
            _mapState.KnownStations = new HashSet<string>(items.Select(i => i.Key), StringComparer.OrdinalIgnoreCase);
            _visibleDirty = true; // re-publish which stations are on screen
        }


        /// <summary>
        /// A label sits just past the downstream-right end of the cross section,
        /// pushed outward along the section's own direction so the text reads as
        /// an extension of the line (Mapsui labels can't be rotated, so this is
        /// the closest we can get to "aligned with the XS").
        /// </summary>
        private static GeometryFeature BuildXsLabelFeature(
            string rs, NetTopologySuite.Geometries.Coordinate first, NetTopologySuite.Geometries.Coordinate last)
        {
            double dx = last.X - first.X;
            double dy = last.Y - first.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            double ux = len > 0 ? dx / len : 1;
            double uy = len > 0 ? dy / len : 0;

            // Approximate label box (Arial 6pt + padding) in screen pixels, then
            // move its centre far enough along (ux, uy) to clear the line end.
            double boxW = rs.Length * 4.0 + 6;
            double boxH = 10;
            double reachX = Math.Abs(ux) > 1e-6 ? boxW / 2 / Math.Abs(ux) : double.MaxValue;
            double reachY = Math.Abs(uy) > 1e-6 ? boxH / 2 / Math.Abs(uy) : double.MaxValue;
            double r = Math.Min(reachX, reachY) + 2;

            var feature = new GeometryFeature
            {
                Geometry = NetTopologySuite.Geometries.GeometryFactory.Default.CreatePoint(
                    new NetTopologySuite.Geometries.Coordinate(last.X, last.Y))
            };
            feature["RS"] = rs;

            // Belt and braces with Style = null on the layer: an explicit, invisible
            // symbol so nothing is ever drawn at the label's anchor point.
            feature.Styles.Add(new SymbolStyle { SymbolScale = 0, Opacity = 0 });

            feature.Styles.Add(new LabelStyle
            {
                LabelColumn = "RS",
                ForeColor = Color.White,
                BackColor = new Brush(new Color(0, 0, 0, 150)),
                CornerRounding = 2,
                Font = new Font { FontFamily = "Arial", Size = 6, Bold = false },
                HorizontalAlignment = LabelStyle.HorizontalAlignmentEnum.Center,
                VerticalAlignment = LabelStyle.VerticalAlignmentEnum.Center,
                MaxVisible = 5,
                Offset = new Offset { X = ux * r, Y = LabelOffsetYSign * uy * r }
            });
            return feature;
        }


        // ── User geometry overlay ────────────────────────────────────────────

        private async Task LoadUserGeometrySettingsAsync()
        {
            try
            {
                var settings = await _settingsRepo.GetSettings();
                if (!string.IsNullOrEmpty(settings.LastProjPath) &&
                    settings.Projects.TryGetValue(settings.LastProjPath, out var proj))
                {
                    _userGeomPaths = proj.GetUserGeometryPaths();
                    _userGeomFallbackEpsg = proj.SourceEpsg;
                }
                else _userGeomPaths = [];
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"LoadUserGeometrySettingsAsync error: {ex.Message}");
            }
        }


        private void KeepHighlightOnTop()
        {
            _map.Layers.Remove(_highlightLayer);
            _map.Layers.Add(_highlightLayer);
        }


        /// <summary>
        /// (Re)builds one overlay layer per user geometry file, or just removes them when
        /// none are set. A bad file is reported to the user only when they just picked it
        /// (<paramref name="justPicked"/>), not on every project open.
        /// </summary>
        private async Task AddLayerUserGeometryAsync(bool notifyUser, string? justPicked = null)
        {
            int version = Interlocked.Increment(ref _userGeomVersion);

            foreach (var old in _map.Layers.Where(l => l.Name != null && l.Name.StartsWith("USER_GEOMETRY")).ToList())
            {
                _map.Layers.Remove(old);
                (old as IDisposable)?.Dispose();
            }

            var picked = (justPicked ?? string.Empty).Split('|', StringSplitOptions.RemoveEmptyEntries);
            int? fallbackEpsg = _userGeomFallbackEpsg;

            int index = 0;
            foreach (var path in _userGeomPaths.ToList())
            {
                if (!File.Exists(path)) continue;
                int layerIndex = index++;

                try
                {
                    // File read, reprojection (including a blocking CRS lookup) and
                    // feature styling are all off the UI thread.
                    var features = await Task.Run(() =>
                    {
                        var result = UserGeometryReader.ReadAsLonLat(path, fallbackEpsg);
                        if (result.Truncated)
                            System.Diagnostics.Debug.WriteLine(
                                $"User geometry: '{Path.GetFileName(path)}' truncated to {UserGeometryReader.MaxFeatures} features.");
                        return BuildUserGeometryFeatures(result.Geometries);
                    });

                    // The list changed while this was loading; the newer call owns the layers.
                    if (version != Volatile.Read(ref _userGeomVersion)) return;

                    string name = $"USER_GEOMETRY_{layerIndex}";
                    // Style = null: without it the layer's default style draws a large white dot
                    // under every point; the per-feature styles are the only ones wanted.
                    var inner = new MemoryLayer { Name = name, Features = features, Style = null };
                    _map.Layers.Add(new RasterizingTileLayer(inner) { Name = name });

                    System.Diagnostics.Debug.WriteLine(
                        $"User geometry: added {features.Count} features from '{Path.GetFileName(path)}'.");
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"User geometry load failed for '{path}':\n{ex}");
                    if (notifyUser && picked.Contains(path, StringComparer.OrdinalIgnoreCase))
                        MessageBox.Show($"{Path.GetFileName(path)}: {ex.Message}", "User Geometry",
                            MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
        }


        // Defaults: points are a red star when the file holds a single feature, otherwise
        // small muted yellow diamonds; polygons use the boundary colour at 40% opacity
        // (60% transparent); lines are orange.
        private static List<IFeature> BuildUserGeometryFeatures(List<NetTopologySuite.Geometries.Geometry> lonLatGeoms)
        {
            var areaFill = new Brush(new Color(_vecBNDYColor.R, _vecBNDYColor.G, _vecBNDYColor.B, 102));
            var areaLine = new Pen(_vecBNDYColor, 2);
            var lineColor = new Pen(new Color(255, 165, 0, 255), 2);
            bool single = lonLatGeoms.Count == 1;

            var features = new List<IFeature>(lonLatGeoms.Count);
            foreach (var g in lonLatGeoms)
            {
                var projected = UserGeometryReader.MapCoordinates(g, c =>
                {
                    var (x, y) = SphericalMercator.FromLonLat(c.X, c.Y);
                    return new NetTopologySuite.Geometries.Coordinate(x, y);
                });

                var feature = new GeometryFeature { Geometry = projected };

                switch (projected)
                {
                    case NetTopologySuite.Geometries.LineString:
                    case NetTopologySuite.Geometries.MultiLineString:
                        feature.Styles.Add(new VectorStyle { Line = lineColor });
                        break;

                    case NetTopologySuite.Geometries.Polygon:
                    case NetTopologySuite.Geometries.MultiPolygon:
                        feature.Styles.Add(new VectorStyle { Fill = areaFill, Outline = areaLine });
                        break;

                    case NetTopologySuite.Geometries.Point:
                    case NetTopologySuite.Geometries.MultiPoint:
                        foreach (var st in PointStyles(single)) feature.Styles.Add(st);
                        break;

                    case NetTopologySuite.Geometries.GeometryCollection:
                        feature.Styles.Add(new VectorStyle { Fill = areaFill, Outline = areaLine, Line = lineColor });
                        foreach (var st in PointStyles(single)) feature.Styles.Add(st);
                        break;

                }

                features.Add(feature);
            }
            return features;

            static IEnumerable<IStyle> PointStyles(bool singleFeature)
            {
                if (singleFeature)
                {
                    // Eight-point star: two squares, one turned 45 degrees.
                    var red = new Brush(new Color(220, 30, 30, 255));
                    var edge = new Pen(Color.Black, 1);
                    yield return new SymbolStyle { SymbolType = SymbolType.Rectangle, SymbolScale = 0.5, Fill = red, Outline = edge };
                    yield return new SymbolStyle { SymbolType = SymbolType.Rectangle, SymbolScale = 0.5, SymbolRotation = 45, Fill = red, Outline = edge };
                }
                else
                {
                    // Small, low-key diamond.
                    yield return new SymbolStyle
                    {
                        SymbolType = SymbolType.Rectangle,
                        SymbolScale = 0.35,
                        SymbolRotation = 45,
                        Fill = new Brush(new Color(215, 190, 90, 220)),
                        Outline = new Pen(new Color(90, 75, 20, 255), 1)
                    };
                }
            }
        }


        private async Task AddLayerShpRiver()
        {
            if (!Path.Exists(_PathRiver)) return;

            var shapeFileProvider = new ShapeFile(_PathRiver) { CRS = "EPSG:4326" };
            var dataSource = new ProjectingProvider(shapeFileProvider) { CRS = "EPSG:3857" };

            var shapefileLayer = new Layer("CL")
            {
                Name = "CL",
                DataSource = dataSource,
                Tag = new OverViewLayerData { IsMapInfoLayer = true },
                Style = new StyleCollection
                {
                    Styles =
                    {
                        new VectorStyle
                        {
                            Line = new Pen { Color = Color.Blue, Width = 1.5f }
                        }
                    }
                }
            };
            _map.Layers.Add(new RasterizingTileLayer(shapefileLayer));
        }


        private Task AddLayerShpTXCnty()
        {
            string shapefilePathTXCnty = Path.Combine(AppContext.BaseDirectory, "SHP", "TX_CNTY.shp");

            if (!Path.Exists(shapefilePathTXCnty)) return Task.CompletedTask;

            var shapeFileProvider = new ShapeFile(shapefilePathTXCnty) { CRS = "EPSG:4326" };
            var dataSource = new ProjectingProvider(shapeFileProvider) { CRS = "EPSG:3857" };

            var shapefileLayer = new Layer("CNTY")
            {
                Name = "CNTY",
                DataSource = dataSource,
                Tag = new OverViewLayerData { IsMapInfoLayer = true },
                Style = new StyleCollection
                {
                    Styles =
                    {
                        new VectorStyle
                        {
                            Fill    = new Brush(Color.Transparent),
                            Outline = new Pen(Color.Black, 2),
                            Opacity = 0.3f
                        },
                        new LabelStyle
                        {
                            Enabled             = true,
                            LabelColumn         = "NAME",
                            BackColor           = new Brush(Color.Transparent),
                            ForeColor           = new Color(_txtLBLColor),
                            Font                = new Font { FontFamily = "Eras", Size = 14, Bold = true },
                            HorizontalAlignment = LabelStyle.HorizontalAlignmentEnum.Center,
                            VerticalAlignment   = LabelStyle.VerticalAlignmentEnum.Center,
                            MaxVisible          = 1000,
                        }
                    }
                }
            };
            _map.Layers.Add(new RasterizingTileLayer(shapefileLayer));
            return Task.CompletedTask;
        }

        /// <summary>
        /// Renders 2D cell results (max WSE where available, else min terrain) as a
        /// point layer, colored by value. Replaces any existing "2D_RESULTS" layer.
        /// No-ops (removing any stale layer) when the plan has no 2D flow areas,
        /// isn't set, or its coordinate system can't be resolved.
        /// </summary>
        private async Task UpdateLayer2DResults(string? planHdfPath)
        {
            var existing = _map.Layers.FirstOrDefault(l => l.Name == "2D_RESULTS");
            if (existing != null)
            {
                _map.Layers.Remove(existing);
                (existing as IDisposable)?.Dispose();
            }
            _lines2DSrcWkt = null;
            RefreshLines2DLayer(); // clears the line overlay until the new plan's projection is known

            if (string.IsNullOrEmpty(planHdfPath) || !File.Exists(planHdfPath))
            {
                System.Diagnostics.Debug.WriteLine(
                    $"UpdateLayer2DResults: no plan HDF path / file missing ('{planHdfPath}') — skipping.");
                return;
            }

            string? geomHdf = HecRasPrjReader.ResolveGeomHdf(planHdfPath);
            if (geomHdf == null)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"UpdateLayer2DResults: could not resolve geometry HDF for '{planHdfPath}' — skipping.");
                return;
            }

            bool has1D, has2D;
            if (ModelDimensionsStore.TryGetKnown(planHdfPath, out var knownDims))
            {
                // Already worked out (and stored in the project JSON) - don't open the HDF again.
                has1D = knownDims is ModelDimensions.OneDOnly or ModelDimensions.Mixed;
                has2D = knownDims is ModelDimensions.TwoDOnly or ModelDimensions.Mixed;
            }
            else
                (has1D, has2D) = HecRasHdfReader.GetModelDimensions(geomHdf);
            System.Diagnostics.Debug.WriteLine(
                $"UpdateLayer2DResults: geom='{Path.GetFileName(geomHdf)}' has1D={has1D} has2D={has2D}");
            if (!has2D) return;

            // HecRas2DHdfReader.Read() calls into PureHDF, which does not appear
            // to be safe to run concurrently with the rest of the app's own HDF
            // reads (1D RAS table loading, shapefile export, etc. on the UI thread)
            // — running it via Task.Run intermittently returned 0 cells for a
            // file that read fine synchronously. Keep this call on the calling
            // thread; only the pure-math reprojection/styling below (no shared
            // native library state) is safe to offload.
            var results = HecRas2DHdfReader.Read(geomHdf, planHdfPath);
            System.Diagnostics.Debug.WriteLine(
                $"UpdateLayer2DResults: HecRas2DHdfReader.Read returned {results.Cells.Count} cells.");
            if (results.Cells.Count == 0) return;

            // Share the cells with the 2D plots (ignored if the lines are for another plan).
            _lines2D.SetCells(results.Cells, planHdfPath);

            // No need to render every cell for a first-pass visual read — sample
            // every Nth one. Cuts CRS resolution, reprojection, and rendering
            // cost by the same factor.
            const int cellDisplayStride = 10;
            var displayCells = cellDisplayStride > 1
                ? results.Cells.Where((c, i) => i % cellDisplayStride == 0).ToList()
                : results.Cells;
            System.Diagnostics.Debug.WriteLine(
                $"UpdateLayer2DResults: displaying {displayCells.Count} of {results.Cells.Count} cells " +
                $"(every {cellDisplayStride}).");

            string? srcWkt = await ResolveCellsSourceWktAsync(displayCells, geomHdf);
            System.Diagnostics.Debug.WriteLine(
                $"UpdateLayer2DResults: resolved source WKT: {(srcWkt == null ? "(none)" : "found")}");
            if (string.IsNullOrEmpty(srcWkt))
            {
                System.Diagnostics.Debug.WriteLine(
                    "UpdateLayer2DResults: could not resolve a coordinate system for the 2D cells — skipping layer.");
                return;
            }

            string tgtWkt = GISUtil.FetchWkt(4326);
            if (string.IsNullOrEmpty(tgtWkt))
            {
                System.Diagnostics.Debug.WriteLine("UpdateLayer2DResults: FetchWkt(4326) failed — skipping.");
                return;
            }

            var transform = GISUtil.CreateTransformation(srcWkt, tgtWkt);

            // Reprojecting and styling up to 100k+ points is CPU-bound — do it
            // off the UI thread. Only _map.Layers.Add below touches UI state.
            var (features, hasResults) = await Task.Run(
                () => BuildCellFeatures(displayCells, transform));

            var layer2D = new MemoryLayer
            {
                Name = "2D_RESULTS",
                Features = features,
                Style = null // the layer's default symbol drew a large white dot per cell
            };

            // 100k+ individually-styled points redrawn every frame is what was
            // making pan/zoom slow — wrap in a RasterizingTileLayer so Mapsui
            // renders once per tile and caches it, instead of re-drawing every
            // point on every pan/zoom.
            _map.Layers.Add(new RasterizingTileLayer(layer2D));
            System.Diagnostics.Debug.WriteLine(
                $"UpdateLayer2DResults: added 2D_RESULTS layer with {features.Count} points (colored by {(hasResults ? "Max WSE" : "Min Terrain")}).");

            // Lines are in the same projection as the cells; draw them only when they
            // belong to this plan (a project switch can run this before the lines load).
            if (string.Equals(_lines2D.PlanHdfPath, planHdfPath, StringComparison.OrdinalIgnoreCase))
            {
                _lines2DSrcWkt = srcWkt;
                RefreshLines2DLayer();
            }
        }

        /// <summary>
        /// Redraws the "Lines2D" overlay: every checked profile line (orange) and
        /// reference line (cyan) from the 2D RAS tab. Removes it when nothing is checked
        /// or the projection isn't known yet.
        /// </summary>
        private void RefreshLines2DLayer()
        {
            try
            {
                var old = _map.Layers.FindLayer("Lines2D").FirstOrDefault();
                if (old != null) _map.Layers.Remove(old);

                var lines = _lines2D.CheckedLines.ToList();
                if (string.IsNullOrEmpty(_lines2DSrcWkt) || lines.Count == 0)
                {
                    _mapControl.Refresh();
                    return;
                }

                string tgtWkt = GISUtil.FetchWkt(4326);
                var transform = GISUtil.CreateTransformation(_lines2DSrcWkt, tgtWkt);
                var factory = NetTopologySuite.Geometries.GeometryFactory.Default;

                var features = new List<IFeature>();
                foreach (var line in lines)
                {
                    int n = line.Points.Length / 2;
                    if (n < 2) continue;

                    var coords = new NetTopologySuite.Geometries.Coordinate[n];
                    for (int i = 0; i < n; i++)
                    {
                        var ll = GISUtil.Reproject(
                            new NetTopologySuite.Geometries.Coordinate(line.Points[i * 2], line.Points[i * 2 + 1]), transform);
                        var (mx, my) = SphericalMercator.FromLonLat(ll.X, ll.Y);
                        coords[i] = new NetTopologySuite.Geometries.Coordinate(mx, my);
                    }

                    var color = line.Kind == Line2DKind.Profile
                        ? new Color(255, 165, 0, 255)
                        : new Color(0, 200, 255, 255);

                    var feature = new GeometryFeature { Geometry = factory.CreateLineString(coords) };
                    feature.Styles.Add(new VectorStyle { Line = new Pen(color, 3) });
                    features.Add(feature);
                }

                var layer = new WritableLayer { Name = "Lines2D", Style = null };
                layer.AddRange(features);
                _map.Layers.Add(layer);
                _mapControl.Refresh();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"MapView.RefreshLines2DLayer error: {ex.Message}");
            }
        }

        /// <summary>
        /// Resolves the source coordinate system for raw 2D cell coordinates as a
        /// WKT string: cached ProjectSettings.SourceEpsg first (shared with the
        /// shapefile exporters), else the geometry HDF's own stored projection
        /// used VERBATIM (RAS 2D geometry is commonly set up in a custom statewide
        /// projection like "NAD83 / Texas Centric Albers Equal Area" that has no
        /// EPSG code at all — forcing it through TryGetEpsgFromWkt just to look the
        /// WKT back up again loses that projection entirely), else a Texas State
        /// Plane guess from the cells' extent as a last resort.
        /// </summary>
        private async Task<string?> ResolveCellsSourceWktAsync(List<HecRas2DCell> cells, string geomHdfPath)
        {
            string projKey = PathHelpers.NormalizeProjKey(_currentProjPath ?? string.Empty);
            var settings = await _settingsRepo.GetSettings();

            if (!string.IsNullOrEmpty(projKey) &&
                settings.Projects.TryGetValue(projKey, out var existing) &&
                existing.SourceEpsg is > 0)
            {
                return GISUtil.FetchWkt(existing.SourceEpsg.Value);
            }

            string? wkt = HecRas2DHdfReader.TryReadProjectionWkt(geomHdfPath);
            System.Diagnostics.Debug.WriteLine(
                wkt == null
                    ? "ResolveCellsSourceWktAsync: no projection attribute found on geometry HDF."
                    : $"ResolveCellsSourceWktAsync: found projection attribute: {wkt}");

            if (!string.IsNullOrEmpty(wkt))
            {
                // Opportunistically cache an EPSG code too, purely so the shapefile
                // exporters can reuse it — but this WKT is authoritative regardless
                // of whether it happens to map to one.
                int maybeEpsg = GISUtil.TryGetEpsgFromWkt(wkt);
                if (maybeEpsg > 0 && !string.IsNullOrEmpty(projKey))
                {
                    if (!settings.Projects.TryGetValue(projKey, out var proj))
                        proj = settings.Projects[projKey] = new ProjectSettings { ProjPath = projKey };
                    proj.SourceEpsg = maybeEpsg;
                    await _settingsRepo.SaveSettings(settings);
                }
                return wkt;
            }

            var extent = new NetTopologySuite.Geometries.Envelope();
            foreach (var c in cells)
                extent.ExpandToInclude(c.CenterX, c.CenterY);
            System.Diagnostics.Debug.WriteLine(
                $"ResolveCellsSourceWktAsync: raw cell extent X[{extent.MinX:0.##}..{extent.MaxX:0.##}] " +
                $"Y[{extent.MinY:0.##}..{extent.MaxY:0.##}], centroid=({(extent.MinX + extent.MaxX) / 2:0.##}, {(extent.MinY + extent.MaxY) / 2:0.##})");

            int guessedEpsg = GISUtil.GuessTexasStatePlaneZone(extent);
            if (guessedEpsg <= 0) return null;

            if (!string.IsNullOrEmpty(projKey))
            {
                if (!settings.Projects.TryGetValue(projKey, out var proj2))
                    proj2 = settings.Projects[projKey] = new ProjectSettings { ProjPath = projKey };
                proj2.SourceEpsg = guessedEpsg;
                await _settingsRepo.SaveSettings(settings);
            }

            return GISUtil.FetchWkt(guessedEpsg);
        }

        /// <summary>
        /// Reprojects cells to map coordinates and builds styled point features.
        /// Runs off the UI thread (see caller) — must not touch _map or any WPF
        /// state. Uses a small cached palette of styles instead of allocating a
        /// new Color/Brush/SymbolStyle per cell; with 100k+ cells that was a
        /// meaningful chunk of both the CPU time and GC pressure.
        /// </summary>
        private static (List<GeometryFeature> features, bool hasResults) BuildCellFeatures(
            List<HecRas2DCell> cells, ICoordinateTransformation transform)
        {
            bool hasResults = cells.Any(c => !double.IsNaN(c.MaxWSE));

            double minVal = double.MaxValue, maxVal = double.MinValue;
            foreach (var c in cells)
            {
                double v = hasResults ? c.MaxWSE : c.MinTerrain;
                if (double.IsNaN(v)) continue;
                if (v < minVal) minVal = v;
                if (v > maxVal) maxVal = v;
            }
            double range = maxVal > minVal ? maxVal - minVal : 1;

            const int paletteSize = 64;
            var palette = new SymbolStyle[paletteSize];
            for (int i = 0; i < paletteSize; i++)
            {
                palette[i] = new SymbolStyle
                {
                    SymbolType = SymbolType.Rectangle,
                    Fill = new Brush(ValueToRampColor(i / (double)(paletteSize - 1))),
                    Outline = null,
                    SymbolScale = 0.04
                };
            }
            var naStyle = new SymbolStyle
            {
                SymbolType = SymbolType.Rectangle,
                Fill = new Brush(new Color(120, 120, 120, 160)),
                Outline = null,
                SymbolScale = 0.04
            };

            var features = new List<GeometryFeature>(cells.Count);
            foreach (var cell in cells)
            {
                var srcCoord = new NetTopologySuite.Geometries.Coordinate(cell.CenterX, cell.CenterY);
                var lonLat = GISUtil.Reproject(srcCoord, transform);
                var (mx, my) = SphericalMercator.FromLonLat(lonLat.X, lonLat.Y);

                double val = hasResults ? cell.MaxWSE : cell.MinTerrain;

                var feature = new GeometryFeature
                {
                    Geometry = new NetTopologySuite.Geometries.Point(mx, my)
                };
                feature["label"] = hasResults
                    ? $"{cell.AreaName} cell {cell.CellIndex}\nMax WSE: {cell.MaxWSE:0.00}\n" +
                      $"Max Depth: {cell.MaxDepth:0.00}\nMax Vel: {cell.MaxVelMag:0.00}"
                    : $"{cell.AreaName} cell {cell.CellIndex}\nMin Terrain: {cell.MinTerrain:0.00}";

                if (double.IsNaN(val))
                {
                    feature.Styles.Add(naStyle);
                }
                else
                {
                    int idx = (int)Math.Round(Math.Clamp((val - minVal) / range, 0, 1) * (paletteSize - 1));
                    feature.Styles.Add(palette[idx]);
                }

                features.Add(feature);
            }

            return (features, hasResults);
        }

        /// <summary>
        /// Simple blue → cyan → yellow → red ramp for a normalized [0,1] value —
        /// low = deep blue, high = red. Good enough for a first-pass 2D overlay;
        /// swap for a proper legend/gradient control later if this needs to be
        /// more than a quick visual read.
        /// </summary>
        private static Color ValueToRampColor(double t)
        {
            t = Math.Clamp(t, 0, 1);

            (byte r, byte g, byte b) low = (0, 0, 180);
            (byte r, byte g, byte b) midLow = (0, 200, 200);
            (byte r, byte g, byte b) midHigh = (255, 255, 0);
            (byte r, byte g, byte b) high = (220, 0, 0);

            static byte Lerp(byte a, byte b, double f) => (byte)(a + (b - a) * f);

            (byte r, byte g, byte b) c;
            if (t < 1.0 / 3)
            {
                double f = t / (1.0 / 3);
                c = (Lerp(low.r, midLow.r, f), Lerp(low.g, midLow.g, f), Lerp(low.b, midLow.b, f));
            }
            else if (t < 2.0 / 3)
            {
                double f = (t - 1.0 / 3) / (1.0 / 3);
                c = (Lerp(midLow.r, midHigh.r, f), Lerp(midLow.g, midHigh.g, f), Lerp(midLow.b, midHigh.b, f));
            }
            else
            {
                double f = (t - 2.0 / 3) / (1.0 / 3);
                c = (Lerp(midHigh.r, high.r, f), Lerp(midHigh.g, high.g, f), Lerp(midHigh.b, high.b, f));
            }

            return new Color(c.r, c.g, c.b, 255);
        }

        private void AddLayerGage()
        {
            var existing = _map.Layers.FirstOrDefault(l => l.Name == "USGS_GAGE");
            if (existing != null)
                _map.Layers.Remove(existing);

            if (_currentGage is null) return;

            var (x, y) = SphericalMercator.FromLonLat(_currentGage.Lon, _currentGage.Lat);
            var point = new NetTopologySuite.Geometries.Point(x, y);

            var feature = new GeometryFeature { Geometry = point };
            feature["label"] = _currentGage.SiteName;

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
                }
            }
                }
            };

            _map.Layers.Add(gageLayer);
        }


        // ExportShpXS/ExportShpRiver and their supporting CRS-resolution
        // helpers were removed — this duplicated GeometryExportCoordinator
        // almost exactly. Export now happens once, centrally, in
        // MapOverView.BuildPaths before ProjectPaths is ever published, so
        // by the time OnPathsReady fires here, _pathXS/_PathRiver already
        // point at files that exist (or the caller decided not to export).

        private async Task ExportAndReloadCLAsync(CancellationToken token)
        {
            // Export already happened upstream — this just picks up the
            // result if the River layer wasn't loaded yet when OnPathsReady/
            // ResetMapView first ran (timing race between MapOverView and
            // MapView initialization).
            if (File.Exists(_PathRiver))
            {
                await Dispatcher.InvokeAsync(async () =>
                {
                    var old = _map.Layers.FindLayer("CL").FirstOrDefault();
                    if (old != null) _map.Layers.Remove(old);

                    await AddLayerShpRiver();
                    _mapControl.Refresh();
                });
            }
        }


        // ── Selection: map click → table, table → map ───────────────────────

        private void OnMapMouseUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (_mouseDownPos is not { } down) return;
            _mouseDownPos = null;

            var up = e.GetPosition(_mapControl);
            if (Math.Abs(up.X - down.X) > 4 || Math.Abs(up.Y - down.Y) > 4) return; // a pan, not a click

            _mapControl.Focus(); // so Esc reaches this control

            // Click a cross section to select it (Ctrl+click adds or removes it from the
            // selection); click on empty map deselects, unless Ctrl is held.
            bool ctrl = System.Windows.Input.Keyboard.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Control);
            if (!SelectStationAt(up, ctrl) && !ctrl) ClearSelection();
        }


        private void ClearSelection()
        {
            if (_selectionVm.SelectedStations.Count == 0) return;

            // Table deselects its rows; OnSelectionChanged clears the highlight.
            _selectionVm.SetSelection([], null, 0, SelectionSource.Map);
        }


        private bool SelectStationAt(System.Windows.Point p, bool additive)
        {
            var vp = _map.Navigator.Viewport;
            if (_xsItems.Count == 0 || vp.Resolution <= 0) return false;

            // Screen (DIPs) → map units. The map is never rotated.
            double wx = vp.CenterX + (p.X - vp.Width / 2) * vp.Resolution;
            double wy = vp.CenterY - (p.Y - vp.Height / 2) * vp.Resolution;
            double tol = 8 * vp.Resolution;

            var pt = NetTopologySuite.Geometries.GeometryFactory.Default.CreatePoint(
                new NetTopologySuite.Geometries.Coordinate(wx, wy));

            XsItem? best = null;
            double bestDist = tol;
            foreach (var item in _xsItems)
            {
                if (wx < item.Env.MinX - tol || wx > item.Env.MaxX + tol ||
                    wy < item.Env.MinY - tol || wy > item.Env.MaxY + tol) continue;

                double d = item.Geom.Distance(pt);
                if (d <= bestDist) { best = item; bestDist = d; }
            }
            if (best == null) return false;

            var row = _plotVm.WselData?.FirstOrDefault(w => MapStateService.StationKey(w.RiverSta) == best.Key);
            // Publish the TABLE's spelling of the station so its row is found.
            string sta = row?.RiverSta ?? best.Rs;

            if (additive)
            {
                var current = _selectionVm.SelectedStations.ToList();
                int at = current.FindIndex(s => MapStateService.StationKey(s) == best.Key);
                if (at >= 0) current.RemoveAt(at); else current.Add(sta);
                _selectionVm.SetSelection(current, current.LastOrDefault(), row?.DELTA ?? 0, SelectionSource.Map);
            }
            else
            {
                _selectionVm.SetSelection([sta], sta, row?.DELTA ?? 0, SelectionSource.Map);
            }
            return true;
        }


        private void OnSelectionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(SelectionViewModel.SelectedStations)) return;

            var stations = _selectionVm.SelectedStations.ToList();

            if (stations.Count == 0)
            {
                // Deselected (click off, Esc, or the table row was cleared).
                Dispatcher.InvokeAsync(() =>
                {
                    _highlightLayer.Clear();
                    _highlightLayer.DataHasChanged();
                    _mapControl.Refresh();
                });
                return;
            }

            // A selection that came from clicking the map is highlighted but must
            // not move the view; one from the table brings the section(s) into view.
            HighlightStations(stations, zoom: _selectionVm.Source == SelectionSource.Table);
        }


        private void HighlightStations(IReadOnlyList<string> stations, bool zoom)
        {
            var items = new List<XsItem>();
            foreach (var sta in stations)
            {
                string key = MapStateService.StationKey(sta);
                var item = _xsItems.FirstOrDefault(x => x.Key == key);
                if (item == null)
                    System.Diagnostics.Debug.WriteLine(
                        $"HighlightStations: no cross section on the map for station '{sta}' (key '{key}').");
                else
                    items.Add(item);
            }
            if (items.Count == 0) return;

            try
            {
                var highlightColor = new Color(255, 255, 0, 230);

                _mapControl.Dispatcher.Invoke(() =>
                {
                    _highlightLayer.Style = new VectorStyle
                    {
                        Line = new Pen(highlightColor, 2),
                        Outline = new Pen(highlightColor, 2),
                        Fill = null,
                        Opacity = 0.75f
                    };

                    _highlightLayer.Clear();
                    foreach (var item in items)
                        _highlightLayer.Add(new GeometryFeature { Geometry = item.Geom });
                    _highlightLayer.DataHasChanged();

                    if (zoom)
                    {
                        if (items.Count == 1) ZoomToXs(items[0]);
                        else ZoomToSelection(items);
                    }

                    _mapControl.Refresh();
                });
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"HighlightStations error: {ex.Message}");
            }
        }


        /// <summary>
        /// Several sections selected: only move the view if one of them is off screen,
        /// and then fit them all (with some margin) so adding a row never jerks the map
        /// while everything is already visible.
        /// </summary>
        private void ZoomToSelection(List<XsItem> items)
        {
            var vp = _map.Navigator.Viewport;
            if (vp.Width <= 0 || vp.Height <= 0 || vp.Resolution <= 0) return;

            double hw = vp.Width * vp.Resolution / 2;
            double hh = vp.Height * vp.Resolution / 2;
            var view = new NetTopologySuite.Geometries.Envelope(
                vp.CenterX - hw, vp.CenterX + hw, vp.CenterY - hh, vp.CenterY + hh);

            var all = new NetTopologySuite.Geometries.Envelope();
            bool allInView = true;
            foreach (var item in items)
            {
                all.ExpandToInclude(item.Env);
                if (!view.Contains(item.Env)) allInView = false;
            }
            if (allInView) return;

            double padX = Math.Max(all.Width * 0.2, 10 * vp.Resolution);
            double padY = Math.Max(all.Height * 0.2, 10 * vp.Resolution);
            _map.Navigator.ZoomToBox(new MRect(
                all.MinX - padX, all.MinY - padY, all.MaxX + padX, all.MaxY + padY));
        }


        /// <summary>
        /// Centres on the section and frames it so it spans about a third of the
        /// smaller window dimension - enough surrounding context to see its
        /// neighbours. Never zooms OUT from a view that is already closer.
        /// (This used to be a fixed resolution of 1, which put a typical section
        /// well off the edge of the map.)
        /// </summary>
        private void ZoomToXs(XsItem item)
        {
            var vp = _map.Navigator.Viewport;
            var c = item.Geom.Centroid;

            double target;
            if (vp.Width > 0 && vp.Height > 0)
            {
                double fit = Math.Max(item.Geom.Length, 1) / (0.35 * Math.Min(vp.Width, vp.Height));
                target = Math.Max(fit, 0.5);
                if (vp.Resolution > 0) target = Math.Min(vp.Resolution, target);
            }
            else target = 5;

            _map.Navigator.CenterOnAndZoomTo(new MPoint(c.X, c.Y), target);
        }


        // ── Which stations are on screen (feeds the table filter) ───────────

        private void CheckViewport()
        {
            var vp = _map.Navigator.Viewport;
            if (vp.Width <= 0 || vp.Height <= 0 || vp.Resolution <= 0) return;

            var cur = (vp.CenterX, vp.CenterY, vp.Resolution, vp.Width, vp.Height);
            if (cur != _lastViewport) SaveCurrentView();
            if (cur == _lastViewport && !_visibleDirty) return;
            _lastViewport = cur;
            _visibleDirty = false;

            if (_xsItems.Count == 0)
            {
                _mapState.PublishVisibleStations(null); // nothing to filter by - show everything
                return;
            }

            double hw = vp.Width * vp.Resolution / 2;
            double hh = vp.Height * vp.Resolution / 2;
            var view = new NetTopologySuite.Geometries.Envelope(
                vp.CenterX - hw, vp.CenterX + hw, vp.CenterY - hh, vp.CenterY + hh);

            var visible = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in _xsItems)
                if (view.Intersects(item.Env)) visible.Add(item.Key);

            _mapState.PublishVisibleStations(visible);
        }


        // ── Live refresh: plan change / recompute ───────────────────────────

        private void OnPlotVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            // WselData is replaced whenever the plan, profile, or the HDF on disk
            // changes (PlotViewModel reloads for all three), so it is the single
            // signal the 1D layer needs.
            if (e.PropertyName == nameof(PlotViewModel.WselData))
                _ = RefreshXsLayerAsync();
        }


        private async Task RefreshXsLayerAsync()
        {
            _xsRefreshCts?.Cancel();
            var cts = _xsRefreshCts = new CancellationTokenSource();

            try
            {
                await Task.Delay(400, cts.Token); // coalesce [] -> data, and bursts of reloads

                await Dispatcher.InvokeAsync(async () =>
                {
                    // No XS layer yet means a full ResetMapView is still building
                    // the map; it reads the same data, so there is nothing to refresh.
                    if (!_map.Layers.FindLayer("XS").Any()) return;

                    var data = _plotVm.WselData;
                    if (data == null) return;

                    await AddLayerShpXS(data);
                    _mapControl.Refresh();
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"MapView.RefreshXsLayer error: {ex.Message}");
            }
        }


        private void OnHdfFileChanged(string path)
        {
            if (string.IsNullOrEmpty(_pathHdfA)) return;
            if (!string.Equals(Path.GetFullPath(path), Path.GetFullPath(_pathHdfA), StringComparison.OrdinalIgnoreCase))
                return;

            // 1D data is refreshed through PlotViewModel (see OnPlotVmPropertyChanged);
            // the 2D results layer reads the HDF directly, so refresh it here.
            Dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    await UpdateLayer2DResults(_pathHdfA);
                    _mapControl.Refresh();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"MapView 2D refresh after recompute failed:\n{ex}");
                }
            });
        }


        private Task AddLayerShpProjects()
        {
            string shapefilePathTXProjs = Path.Combine(AppContext.BaseDirectory, "SHP", "TX_PROJS.shp");
            var shapeFileSource = new ShapeFile(shapefilePathTXProjs, true);

            var shapefileLayer = new Layer()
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


        private static List<string> GetAllLayerNames(Client.WmsServerLayer layer)
        {
            var layerNames = new List<string>();
            if (!string.IsNullOrEmpty(layer.Name))
                layerNames.Add(layer.Name);

            foreach (var childLayer in layer.ChildLayers)
                layerNames.AddRange(GetAllLayerNames(childLayer));

            return layerNames;
        }

        private string? FindShapefileByName(string searchText)
        {
            string? dir = Path.GetDirectoryName(_pathHMS);
            if (string.IsNullOrEmpty(dir)) return null;

            string mapsPath = Path.GetFullPath(Path.Combine(dir, "maps"));
            if (!Directory.Exists(mapsPath))
            {
                System.Diagnostics.Debug.WriteLine($"MapView Maps folder not found: {mapsPath}");
                return null;
            }

            string? match = Directory.GetFiles(mapsPath, "*.shp", SearchOption.AllDirectories)
                .FirstOrDefault(f => Path.GetFileNameWithoutExtension(f)
                    .Contains(searchText, StringComparison.OrdinalIgnoreCase));

            if (!Path.Exists(match)) return null;
            return Path.GetFullPath(match);
        }

        private void UtilInfo()
        {
            var wList = _map.Widgets.ToList();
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
                System.Diagnostics.Debug.WriteLine("END UtilInfo!!");
            }
        }

        private static void UtilInfoTextBox(string infoText) =>
            System.Diagnostics.Debug.WriteLine($"infoText: {infoText} \n");

        private static MemoryLayer CreateDarkBackdropLayer()
        {
            var box = new NetTopologySuite.Geometries.Envelope(
                -20037508.34, 20037508.34,
                -20037508.34, 20037508.34);
            var poly = new NetTopologySuite.Geometries.GeometryFactory().ToGeometry(box);

            return new MemoryLayer("Backdrop")
            {
                Features = [new GeometryFeature { Geometry = poly }],
                Style = new VectorStyle
                {
                    Fill = new Brush(new Mapsui.Styles.Color(30, 30, 30, 255)),
                    Outline = null
                }
            };
        }

        private async Task FadeInTileLayerAsync(CancellationToken token)
        {
            var tileLayer = _map.Layers.OfType<TileLayer>().FirstOrDefault();
            if (tileLayer == null) return;

            await Dispatcher.InvokeAsync(() =>
            {
                tileLayer.Opacity = 0.55;
                _mapControl.Refresh();
            });
        }

    }
}