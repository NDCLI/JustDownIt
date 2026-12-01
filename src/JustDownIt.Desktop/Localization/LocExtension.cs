using System.Windows.Data;
using System.Windows.Markup;

namespace JustDownIt.Desktop.Localization;

/// <summary>
/// <c>Text="{loc:Loc Nav_AddUrl}"</c> — binds to <see cref="LocalizationManager.Instance"/>
/// and refreshes automatically whenever language changes at runtime.
/// </summary>
[MarkupExtensionReturnType(typeof(object))]
public sealed class LocExtension : MarkupExtension
{
    public LocExtension()
    {
    }

    public LocExtension(string key)
    {
        Key = key;
    }

    [ConstructorArgument("key")]
    public string Key { get; set; } = string.Empty;

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var binding = new Binding($"[{Key}]")
        {
            Source = LocalizationManager.Instance,
            Mode = BindingMode.OneWay
        };

        return binding.ProvideValue(serviceProvider);
    }
}
