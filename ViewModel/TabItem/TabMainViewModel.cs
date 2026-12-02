namespace HydroExplorer.ViewModel.TabItem
{
    internal class TabMainViewModel : TabViewModelBase
    {
        private string _header = "1D RAS";
        public override string Header
        {
            get => _header;
            set { _header = value; OnPropertyChanged(nameof(Header)); }
        }
    }
}