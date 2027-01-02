using System.ComponentModel;

namespace MoonlightWinUI;

// The popup and the collapsed selection may use distinct presenters.
#if !LOCALE_TESTS
[Microsoft.UI.Xaml.Data.Bindable]
#endif
public sealed class LanguageOption : INotifyPropertyChanged
{
    private readonly string _source;
    public string Text { get; private set; }
    public event PropertyChangedEventHandler? PropertyChanged;
    internal LanguageOption(string source)
    {
        _source = source;
        Text = Locale.T(source);
    }
    internal void Refresh()
    {
        var next = Locale.T(_source);
        if (next == Text) return;
        Text = next;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Text)));
    }
    public override string ToString() => Text;
}
