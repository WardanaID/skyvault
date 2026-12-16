using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SkyVault.App.Controls;
using SkyVault.App.Services;
using Windows.UI;

namespace SkyVault.App.Views;

public sealed partial class FavoritesPage
{
    private static readonly SolidColorBrush SelectedChipBgBrush = new(Color.FromArgb(46, 56, 189, 248));
    private static readonly SolidColorBrush SelectedChipBorderBrush = new(Color.FromArgb(170, 56, 189, 248));
    private static readonly SolidColorBrush TransparentBrush = new(Color.FromArgb(0, 0, 0, 0));

    private void RebuildTagFilterChips()
    {
        if (!_isPageConstructed || TagFilterChipsPanel is null) return;

        TagFilterChipsPanel.Children.Clear();
        if (ViewModel.CatalogTags.Count == 0) return;

        var primaryText = ResolveThemeBrush("VaultPrimaryTextBrush", SelectedChipBorderBrush);
        var secondaryText = ResolveThemeBrush("VaultSecondaryTextBrush", SelectedChipBorderBrush);
        var accentBrush = ResolveThemeBrush("VaultAccentBrush", SelectedChipBorderBrush);
        var defaultBg = ResolveThemeBrush("VaultHudSubCardBrush", TransparentBrush);
        var defaultBorder = ResolveThemeBrush("VaultCardBorderBrush", TransparentBrush);

        bool allTagsActive = string.IsNullOrWhiteSpace(ViewModel.SelectedTagFilter);
        TagFilterChipsPanel.Children.Add(CreateTagFilterButton(
            label: ViewModel.Loc.FavoritesAllTagsPill,
            countText: null,
            tagFilterValue: null,
            isActive: allTagsActive,
            showTagIcon: false,
            primaryText,
            secondaryText,
            accentBrush,
            defaultBg,
            defaultBorder));

        foreach (var tag in ViewModel.CatalogTags)
        {
            bool isActive = !allTagsActive &&
                            string.Equals(ViewModel.SelectedTagFilter, tag.Name, StringComparison.OrdinalIgnoreCase);

            TagFilterChipsPanel.Children.Add(CreateTagFilterButton(
                label: tag.Name,
                countText: tag.Count.ToString(),
                tagFilterValue: tag.Name,
                isActive: isActive,
                showTagIcon: true,
                primaryText,
                secondaryText,
                accentBrush,
                defaultBg,
                defaultBorder));
        }

        if (UiScalingService.Instance.ShouldApplyTextScale)
        {
            UiScalingService.Instance.ApplyTextScaleToSubtree(TagFilterChipsPanel);
        }
    }

    private Button CreateTagFilterButton(
        string label,
        string? countText,
        string? tagFilterValue,
        bool isActive,
        bool showTagIcon,
        Brush primaryText,
        Brush secondaryText,
        Brush accentBrush,
        Brush defaultBg,
        Brush defaultBorder)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center
        };

        if (showTagIcon)
        {
            row.Children.Add(new VaultIcon
            {
                Symbol = VaultSymbol.Tag,
                FontSize = 10.5,
                Foreground = isActive ? accentBrush : secondaryText,
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        row.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = isActive ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
            Foreground = isActive ? primaryText : secondaryText,
            VerticalAlignment = VerticalAlignment.Center
        });

        if (!string.IsNullOrEmpty(countText))
        {
            row.Children.Add(new TextBlock
            {
                Text = countText,
                FontSize = 11,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = isActive ? accentBrush : secondaryText,
                Opacity = isActive ? 1.0 : 0.75,
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        var btn = new Button
        {
            Padding = new Thickness(10, 4, 10, 4),
            MinHeight = 0,
            MinWidth = 0,
            CornerRadius = new CornerRadius(14),
            Background = isActive ? SelectedChipBgBrush : defaultBg,
            BorderBrush = isActive ? SelectedChipBorderBrush : defaultBorder,
            BorderThickness = new Thickness(1),
            Tag = tagFilterValue ?? string.Empty,
            Content = row
        };
        btn.Click += OnTagFilterChipClicked;
        return btn;
    }

    private void OnTagFilterChipClicked(object sender, RoutedEventArgs e)
    {
        if (!_isPageConstructed || sender is not Button { Tag: string rawTag }) return;
        StopActiveHoverPreview();

        if (string.IsNullOrWhiteSpace(rawTag))
        {
            ViewModel.SelectedTagFilter = null;
        }
        else if (string.Equals(ViewModel.SelectedTagFilter, rawTag, StringComparison.OrdinalIgnoreCase))
        {
            ViewModel.SelectedTagFilter = null;
        }
        else
        {
            ViewModel.SelectedTagFilter = rawTag;
        }
    }

    private Brush ResolveThemeBrush(string key, Brush fallback)
    {
        string themeKey = ActualTheme == ElementTheme.Light ? "Light" : "Dark";
        if (TryFindThemeBrush(Application.Current.Resources, themeKey, key, out var themedBrush))
        {
            return themedBrush;
        }
        if (Application.Current.Resources.TryGetValue(key, out var val) && val is Brush brush)
        {
            return brush;
        }
        return fallback;
    }

    private static bool TryFindThemeBrush(ResourceDictionary dict, string themeKey, string brushKey, out Brush brush)
    {
        if (dict.ThemeDictionaries.TryGetValue(themeKey, out var themeObj) &&
            themeObj is ResourceDictionary themeDict &&
            themeDict.TryGetValue(brushKey, out var val) &&
            val is Brush found)
        {
            brush = found;
            return true;
        }

        foreach (var merged in dict.MergedDictionaries)
        {
            if (TryFindThemeBrush(merged, themeKey, brushKey, out brush))
            {
                return true;
            }
        }

        brush = TransparentBrush;
        return false;
    }
}
