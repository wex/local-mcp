using System.Windows.Markup;

namespace LocalMcp.App.Localization;

/// <summary>
/// <c>{l:T Area.Name}</c> in XAML, with
/// <c>xmlns:l="clr-namespace:LocalMcp.App.Localization"</c>: the text for the key in the UI
/// culture (<see cref="T"/>). The language is fixed for the process, so the value is read once.
/// </summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TExtension : MarkupExtension
{
    public TExtension()
    {
    }

    public TExtension(string key)
    {
        Key = key;
    }

    [ConstructorArgument("key")]
    public string Key { get; set; } = string.Empty;

    public override object ProvideValue(IServiceProvider serviceProvider) => T.Get(Key);
}
