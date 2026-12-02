using System.Windows.Controls;

namespace HydroExplorer.View.TabItem
{
    public partial class TabMain2DView : UserControl
    {
        public TabMain2DView()
        {
            InitializeComponent();
            TabMainView.HostSharedMap(MapContainer);
        }
    }
}
