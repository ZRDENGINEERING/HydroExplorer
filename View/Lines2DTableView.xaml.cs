using HydroExplorer.ViewModel;
using Microsoft.Extensions.DependencyInjection;
using System.Windows.Controls;

namespace HydroExplorer.View
{
    public partial class Lines2DTableView : UserControl
    {
        public Lines2DTableView()
        {
            InitializeComponent();
            DataContext = App.ServiceProvider.GetRequiredService<Lines2DViewModel>();
        }
    }
}
