using HydroExplorer.Helpers;
using HydroExplorer.Utils;
using HydroExplorer.ViewModel;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.ObjectModel;


namespace HydroExplorer.ViewModel.TabItem
{
    public class TabControlViewModel : TabViewModelBase
    {
        private string _header = "Tabs";
        public override string Header
        {
            get => _header;
            set { _header = value; OnPropertyChanged(); }
        }

        public ObservableCollection<TabItemViewModel> Tabs { get; set; }
        public static string CurrentTopTab { get; private set; } = "Info";

        public const string Tab1D = "1D RAS";
        public const string Tab2D = "2D RAS";


        private TabItemViewModel? _selectedTab;
        public TabItemViewModel? SelectedTab
        {
            get => _selectedTab;
            set
            {
                if (value?.Header == "HMS Charts" && value.Content == null)
                    value.Content = new TabChartViewModel();

                _selectedTab = value;
                OnPropertyChanged();

                if (value?.Header != null)
                {
                    CurrentTopTab = value.Header;

                    EventBus.RaiseTopTabChanged(value.Header);
                }
            }
        }



        public TabControlViewModel()
        {
            var tabInfoVM = App.ServiceProvider.GetRequiredService<TabInfoViewModel>();

            Tabs =
            [
                new TabItemViewModel { Header = "Info",    Content = tabInfoVM },
                new TabItemViewModel { Header = Tab1D,    Content = new TabMainViewModel() },
                new TabItemViewModel { Header = Tab2D,    Content = new TabMain2DViewModel(), IsVisible = false },
                new TabItemViewModel { Header = "HMS Charts",  Content = null },
                new TabItemViewModel { Header = "Calibration", Content = new TabCalibrationViewModel() },
                new TabItemViewModel { Header = "Publish", Content = new TabPublishViewModel() },
                new TabItemViewModel { Header = "BlankTop",  Content = new TabSettingsViewModel() }
            ];

            SelectedTab = Tabs[0];
            EventBus.RaiseTopTabChanged("Info");

            // Create the shared 2D line state now so it hears every plan change
            // from startup, even before the 2D RAS tab is ever shown.
            _ = App.ServiceProvider.GetRequiredService<Lines2DViewModel>();

            // Show the 1D RAS or 2D RAS tab (or both) to match the open project.
            ApplyDimensions(EventBus.CurrentModelDimensions);
            EventBus.ModelDimensionsChanged += dims =>
                System.Windows.Application.Current.Dispatcher.Invoke(() => ApplyDimensions(dims));

            EventBus.TopTabRequested += header =>
                System.Windows.Application.Current.Dispatcher.Invoke(() =>
                {
                    var tab = Tabs.FirstOrDefault(t => t.Header == header);
                    if (tab != null && !ReferenceEquals(tab, SelectedTab))
                        SelectedTab = tab;
                });
        }

        /// <summary>
        /// 1D-only (or not yet known) -> 1D RAS; 2D-only -> 2D RAS; mixed -> both.
        /// If the tab being viewed disappears, switch to its sibling so the user
        /// stays on "the RAS tab" rather than being bounced to Info.
        /// </summary>
        private void ApplyDimensions(ModelDimensions dims)
        {
            var t1 = Tabs.First(t => t.Header == Tab1D);
            var t2 = Tabs.First(t => t.Header == Tab2D);

            t1.IsVisible = dims != ModelDimensions.TwoDOnly;
            t2.IsVisible = dims is ModelDimensions.TwoDOnly or ModelDimensions.Mixed;

            if (SelectedTab is { IsVisible: false })
                SelectedTab = ReferenceEquals(SelectedTab, t1) ? t2 : t1;
        }
    }
}