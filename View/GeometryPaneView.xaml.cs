using HydroExplorer.Helpers;
using System.Windows;
using System.Windows.Controls;

namespace HydroExplorer.View
{
    public partial class GeometryPaneView : UserControl
    {
        public GeometryPaneView()
        {
            InitializeComponent();
        }

        // Delete removes the selected user geometry file from the map.
        private void UserGeometry_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key != System.Windows.Input.Key.Delete) return;
            if (sender is ListBox { SelectedItem: GeometryPathEntry entry, DataContext: HydroExplorer.ViewModel.TabItem.TabViewModelBase vm })
            {
                vm.RemoveUserGeometryCommand.Execute(entry.ShpPath);
                e.Handled = true;
            }
        }
    }
}
