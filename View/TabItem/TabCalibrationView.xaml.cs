using System.Windows.Controls;

namespace HydroExplorer.View.TabItem
{
    public partial class TabCalibrationView : UserControl
    {
        public TabCalibrationView()
        {
            InitializeComponent();
            TabInfoView.HostSharedOverview(MapContainer);
        }
    }
}
