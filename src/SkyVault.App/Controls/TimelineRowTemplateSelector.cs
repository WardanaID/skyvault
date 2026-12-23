using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SkyVault.Core.Models;

namespace SkyVault.App.Controls;

/// <summary>
/// Selects between compact date section header rows and pooled multi-column card rows
/// inside row-virtualized timeline &amp; favorites ListViews.
/// </summary>
public sealed class TimelineRowTemplateSelector : DataTemplateSelector
{
    public DataTemplate? HeaderTemplate { get; set; }
    public DataTemplate? CardRowTemplate { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item)
    {
        return item is TimelineRowEntry entry && entry.IsHeader
            ? HeaderTemplate
            : CardRowTemplate;
    }

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container)
    {
        return SelectTemplateCore(item);
    }
}
