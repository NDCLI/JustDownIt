using CommunityToolkit.Mvvm.ComponentModel;
using Wpf.Ui.Controls;

namespace JustDownIt.Desktop.ViewModels;

public sealed partial class SidebarFilterOption : ObservableObject
{
    public SidebarFilterOption(string key, string labelKey, string label, SymbolRegular icon)
    {
        Key = key;
        LabelKey = labelKey;
        _label = label;
        Icon = icon;
    }

    public string Key { get; }
    public string LabelKey { get; }
    public SymbolRegular Icon { get; }

    [ObservableProperty]
    private string _label;

    [ObservableProperty]
    private int _count;
}

public sealed partial class LocalizedOptionItem : ObservableObject
{
    public LocalizedOptionItem(string value, string labelKey, string label)
    {
        Value = value;
        LabelKey = labelKey;
        _label = label;
    }

    public string Value { get; }
    public string LabelKey { get; }

    [ObservableProperty]
    private string _label;
}
