using System.Windows.Data;
using System.Windows.Markup;

namespace Uninstaller.App.Localization;

/// <summary>
/// <c>{l:Loc Key}</c>: a one-way binding to <see cref="LocalizationService.Shared"/>[Key], so the text follows a language
/// switch without a restart (F-006 FR-2, FR-4).
/// </summary>
[MarkupExtensionReturnType(typeof(object))]
public sealed class LocExtension(string key) : MarkupExtension
{
    [ConstructorArgument("key")]
    public string Key { get; } = key ?? throw new ArgumentNullException(nameof(key));

    public override object ProvideValue(IServiceProvider serviceProvider) =>
        new Binding($"[{Key}]") { Source = LocalizationService.Shared, Mode = BindingMode.OneWay }.ProvideValue(serviceProvider);
}
