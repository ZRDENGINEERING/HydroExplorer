using Microsoft.Extensions.DependencyInjection;

namespace HydroExplorer.ViewModel.TabItem
{
    /// <summary>
    /// Calibration tab. The regression inputs (Omega) still live on the shared
    /// TabInfoViewModel — its commands and the Omega plot hook into them — so this
    /// just exposes that instance for the view to bind to.
    /// </summary>
    public class TabCalibrationViewModel : TabViewModelBase
    {
        private string _header = "Calibration";
        public override string Header
        {
            get => _header;
            set { _header = value; OnPropertyChanged(nameof(Header)); }
        }

        public TabInfoViewModel Info { get; } =
            App.ServiceProvider.GetRequiredService<TabInfoViewModel>();
    }
}
