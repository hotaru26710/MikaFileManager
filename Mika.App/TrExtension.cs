global using static Mika.Core.UiText;
using Microsoft.UI.Xaml.Markup;

namespace Mika;

[MarkupExtensionReturnType(ReturnType = typeof(string))]
public sealed class TrExtension : MarkupExtension
{
    public string Key { get; set; } = "";
    protected override object ProvideValue() => T(Key);
}
