namespace HydroExplorer.ViewModel.TabItem
{
    internal class TabMain2DViewModel : TabViewModelBase
    {
        private string _header = "2D RAS";
        public override string Header
        {
            get => _header;
            set { _header = value; OnPropertyChanged(nameof(Header)); }
        }
    }
}
