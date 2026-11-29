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

            _mapView ??= new MapView();

            // The previous TabMainView may still be holding the map; a WPF element
            // can only have one logical parent, so release it first.
            if (_mapView.Parent is ContentControl previous)
                previous.Content = null;

            MapContainer.Content = _mapView;
        }

        private void DataGridView_PreviewMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
        {
            e.Handled = false;
        }
    }
}