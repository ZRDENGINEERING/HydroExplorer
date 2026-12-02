using System.ComponentModel;

public class TabItemViewModel : INotifyPropertyChanged
{
    public string Header { get; set; }

    // Hidden tabs (e.g. 1D RAS on a 2D-only project) stay in the collection so
    // they keep their state; the tab strip just collapses them.
    private bool _isVisible = true;
    public bool IsVisible
    {
        get => _isVisible;
        set
        {
            if (_isVisible == value) return;
            _isVisible = value;
            OnPropertyChanged(nameof(IsVisible));
        }
    }

    private object? _content;
    public object? Content
    {
        get => _content;
        set { _content = value; OnPropertyChanged(nameof(Content)); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged(string name)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}