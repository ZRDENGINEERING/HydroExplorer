using System.Windows.Controls;

namespace HydroExplorer.View.TabItem
{
    public partial class TabInfoView : UserControl
    {
        private static MapOverView? _mapOverView;

        public TabInfoView()
        {
            InitializeComponent();
            HostSharedOverview(MapContainer);
        }

        /// <summary>
        /// Puts the session's single overview map into <paramref name="container"/>.
        /// Shared by the Info and Calibration tabs so both show the same map.
        /// </summary>
        internal static void HostSharedOverview(ContentControl container)
        {
            _mapOverView ??= new MapOverView();

            // The other tab's view may still hold it; release first (one parent only).
            if (_mapOverView.Parent is ContentControl previous)
                previous.Content = null;

            container.Content = _mapOverView;
        }
    }
}