using System.Windows.Controls;


namespace HydroExplorer.View.TabItem
{
    public partial class TabMainView : UserControl
    {
        // One map for the whole session. This view is rebuilt every time the tab is
        // selected; the map is not, so its pan/zoom, layers and event listeners
        // carry over instead of being recreated (and re-zoomed) on each return.
        private static MapView? _mapView;

        public TabMainView()
        {
            InitializeComponent();
            DataContext = this;

            HostSharedMap(MapContainer);
        }

        /// <summary>
        /// Puts the session's single map into <paramref name="container"/>. Shared by
        /// the 1D RAS and 2D RAS tabs so switching between them keeps the same map.
        /// </summary>
        internal static void HostSharedMap(ContentControl container)
        {
            _mapView ??= new MapView();

            // The previous host may still be holding the map; a WPF element
            // can only have one logical parent, so release it first.
            if (_mapView.Parent is ContentControl previous)
                previous.Content = null;

            container.Content = _mapView;
        }

        private void DataGridView_PreviewMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
        {
            e.Handled = false;
        }
    }
}