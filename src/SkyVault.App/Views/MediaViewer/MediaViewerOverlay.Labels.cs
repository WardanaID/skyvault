using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SkyVault.App.Controls;
using SkyVault.App.Helpers;
using SkyVault.App.Services;
using SkyVault.Core.Localization;
using SkyVault.Core.Models;
using Windows.UI;

namespace SkyVault.App.Views;

public sealed partial class MediaViewerOverlay
{
    private static readonly SolidColorBrush FavoriteActiveForegroundBrush = new(Color.FromArgb(255, 245, 158, 11));
    private static readonly SolidColorBrush FavoriteActiveBackgroundBrush = new(Color.FromArgb(42, 245, 158, 11));
    private static readonly SolidColorBrush FavoriteActiveBorderBrush = new(Color.FromArgb(145, 245, 158, 11));
    private static readonly SolidColorBrush TagActiveBackgroundBrush = new(Color.FromArgb(38, 56, 189, 248));
    private static readonly SolidColorBrush TagActiveBorderBrush = new(Color.FromArgb(115, 56, 189, 248));
    private static readonly SolidColorBrush TagChipBackgroundBrush = new(Color.FromArgb(34, 56, 189, 248));
    private static readonly SolidColorBrush TagChipBorderBrush = new(Color.FromArgb(100, 56, 189, 248));

    private void RefreshCurrentItemLabelUi()
    {
        if (!_isComponentInitialized || _currentItem is null)
        {
            return;
        }

        var loc = LocalizationService.Instance;
        bool isFav = _currentItem.IsFavorite;
        var cardBg = ResolveThemeBrush("VaultElevatedCardBrush", TransparentBrush);
        var cardBorder = ResolveThemeBrush("VaultCardBorderBrush", TransparentBrush);
        var primaryText = ResolveThemeBrush("VaultPrimaryTextBrush", FavoriteActiveForegroundBrush);
        var secondaryText = ResolveThemeBrush("VaultSecondaryTextBrush", FavoriteActiveForegroundBrush);
        var accentBrush = ResolveThemeBrush("VaultAccentBrush", TagActiveBorderBrush);

        // Top-bar Favorite Button
        TopFavoriteIcon.Symbol = isFav ? VaultSymbol.Star : VaultSymbol.StarOutline;
        TopFavoriteIcon.Foreground = isFav ? FavoriteActiveForegroundBrush : secondaryText;
        TopFavoriteBtn.Background = isFav ? FavoriteActiveBackgroundBrush : cardBg;
        TopFavoriteBtn.BorderBrush = isFav ? FavoriteActiveBorderBrush : cardBorder;
        ToolTipService.SetToolTip(TopFavoriteBtn, isFav ? loc["ViewerFavoriteRemoveTip"] : loc["ViewerFavoriteAdd"]);

        // Sidebar Detail Drawer Favorite Button
        DrawerFavoriteIcon.Symbol = isFav ? VaultSymbol.Star : VaultSymbol.StarOutline;
        DrawerFavoriteIcon.Foreground = isFav ? FavoriteActiveForegroundBrush : secondaryText;
        DrawerFavoriteText.Text = isFav ? loc["ViewerFavoriteActive"] : loc["ViewerFavoriteAdd"];
        DrawerFavoriteText.Foreground = isFav ? FavoriteActiveForegroundBrush : primaryText;
        DrawerFavoriteBtn.Background = isFav ? FavoriteActiveBackgroundBrush : cardBg;
        DrawerFavoriteBtn.BorderBrush = isFav ? FavoriteActiveBorderBrush : cardBorder;
        ToolTipService.SetToolTip(DrawerFavoriteBtn, isFav ? loc["ViewerFavoriteRemoveTip"] : loc["ViewerFavoriteAdd"]);

        // Top-bar Tag Button
        int tagCount = _currentItem.TagCount;
        bool hasTags = tagCount > 0;
        TopTagBtn.Background = hasTags ? TagActiveBackgroundBrush : cardBg;
        TopTagBtn.BorderBrush = hasTags ? TagActiveBorderBrush : cardBorder;
        TopTagIcon.Foreground = hasTags ? accentBrush : secondaryText;
        TopTagCountText.Text = tagCount.ToString();
        TopTagCountText.Foreground = accentBrush;
        TopTagCountText.Visibility = hasTags ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(
            TopTagBtn,
            hasTags ? $"{loc["ViewerTagButtonTooltip"]} ({_currentItem.TagsSummaryText})" : loc["ViewerTagButtonTooltip"]);

        // Sidebar Detail Drawer Tags Header & Chips
        DrawerTagsLabelText.Text = hasTags ? $"{loc["ViewerTagsLabel"]} ({tagCount})" : loc["ViewerTagsLabel"];

        var tagsSnapshot = _currentItem.Tags.ToList();
        RebuildTagChipsPanel(DrawerTagChipsPanel, DrawerTagEmptyHint, tagsSnapshot, primaryText, accentBrush, loc["ViewerTagRemoveTooltip"]);
        RebuildTagChipsPanel(TopTagChipsPanel, TopTagEmptyHint, tagsSnapshot, primaryText, accentBrush, loc["ViewerTagRemoveTooltip"]);
    }

    private void RebuildTagChipsPanel(
        FlowWrapPanel panel,
        TextBlock emptyHint,
        IReadOnlyList<string> tags,
        Brush primaryText,
        Brush accentBrush,
        string removeTooltip)
    {
        panel.Children.Clear();
        bool hasTags = tags.Count > 0;
        panel.Visibility = hasTags ? Visibility.Visible : Visibility.Collapsed;
        emptyHint.Visibility = hasTags ? Visibility.Collapsed : Visibility.Visible;

        foreach (var tag in tags)
        {
            var chip = new Border
            {
                Padding = new Thickness(9, 3, 4, 3),
                CornerRadius = new CornerRadius(12),
                Background = TagChipBackgroundBrush,
                BorderBrush = TagChipBorderBrush,
                BorderThickness = new Thickness(1)
            };

            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                VerticalAlignment = VerticalAlignment.Center
            };

            row.Children.Add(new VaultIcon
            {
                Symbol = VaultSymbol.Tag,
                FontSize = 10,
                Foreground = accentBrush,
                VerticalAlignment = VerticalAlignment.Center
            });

            row.Children.Add(new TextBlock
            {
                Text = tag,
                FontSize = 11.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = primaryText,
                MaxWidth = 175,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            });

            var removeBtn = new Button
            {
                Padding = new Thickness(4, 2, 4, 2),
                MinWidth = 0,
                MinHeight = 0,
                CornerRadius = new CornerRadius(8),
                Background = TransparentBrush,
                BorderThickness = new Thickness(0),
                Tag = tag,
                VerticalAlignment = VerticalAlignment.Center,
                Content = new VaultIcon
                {
                    Symbol = VaultSymbol.Dismiss,
                    FontSize = 9,
                    Foreground = primaryText,
                    Opacity = 0.78
                }
            };
            ToolTipService.SetToolTip(removeBtn, removeTooltip);
            removeBtn.Click += OnRemoveTagChipClicked;
            row.Children.Add(removeBtn);

            chip.Child = row;
            panel.Children.Add(chip);
        }

        if (hasTags && UiScalingService.Instance.ShouldApplyTextScale)
        {
            UiScalingService.Instance.ApplyTextScaleToSubtree(panel);
        }
    }

    private void OnToggleFavoriteClicked(object sender, RoutedEventArgs e)
    {
        if (_currentItem is null || _viewModel is null) return;

        bool nowFavorite = _viewModel.ToggleFavorite(_currentItem);
        RefreshCurrentItemLabelUi();

        if (nowFavorite && sender is UIElement btn)
        {
            CompositionMotionHelper.AnimateCardScale(btn, 1.08f);
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                CompositionMotionHelper.AnimateCardScale(btn, 1.0f));
        }
    }

    private void OnRemoveTagChipClicked(object sender, RoutedEventArgs e)
    {
        if (_currentItem is null || _viewModel is null || sender is not Button { Tag: string tagName })
        {
            return;
        }

        if (_viewModel.RemoveTagFromItem(_currentItem, tagName))
        {
            RefreshCurrentItemLabelUi();
            RefreshTagSuggestBoxItems(DrawerTagSuggestBox, DrawerTagSuggestBox.Text, openIfHasMatches: false);
            if (_isTopTagFlyoutOpen)
            {
                RefreshTagSuggestBoxItems(TopTagSuggestBox, TopTagSuggestBox.Text, openIfHasMatches: false);
            }
        }
    }

    private void OnTagSuggestBoxGotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is AutoSuggestBox box)
        {
            RefreshTagSuggestBoxItems(box, box.Text, openIfHasMatches: true);
        }
    }

    private void OnTagSuggestBoxTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is AutoSuggestBox box && !box.IsSuggestionListOpen)
        {
            RefreshTagSuggestBoxItems(box, box.Text, openIfHasMatches: true);
        }
    }

    private void OnTagSuggestBoxTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (_suppressTagSuggestTextChanged || args.Reason != AutoSuggestionBoxTextChangeReason.UserInput)
        {
            return;
        }

        RefreshTagSuggestBoxItems(sender, sender.Text, openIfHasMatches: true);
    }

    private void OnTagSuggestBoxQuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        string? rawInput = args.ChosenSuggestion is TagSummaryItem chosen
            ? chosen.Name
            : args.QueryText;
        CommitTagInput(sender, rawInput);
    }

    private void OnDrawerAddTagClicked(object sender, RoutedEventArgs e)
    {
        CommitTagInput(DrawerTagSuggestBox, DrawerTagSuggestBox.Text);
    }

    private void OnTopAddTagClicked(object sender, RoutedEventArgs e)
    {
        CommitTagInput(TopTagSuggestBox, TopTagSuggestBox.Text);
    }

    private void CommitTagInput(AutoSuggestBox box, string? rawInput)
    {
        if (_currentItem is null || _viewModel is null) return;

        string textToCommit = rawInput?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(textToCommit))
        {
            _viewModel.AddTagsToItem(_currentItem, textToCommit);
            RefreshCurrentItemLabelUi();
        }

        _suppressTagSuggestTextChanged = true;
        box.Text = string.Empty;
        box.IsSuggestionListOpen = false;
        _suppressTagSuggestTextChanged = false;

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
        {
            _suppressTagSuggestTextChanged = true;
            box.Text = string.Empty;
            box.IsSuggestionListOpen = false;
            _suppressTagSuggestTextChanged = false;
            RefreshTagSuggestBoxItems(box, string.Empty, openIfHasMatches: false);
        });
    }

    private void RefreshTagSuggestBoxItems(AutoSuggestBox box, string? query, bool openIfHasMatches)
    {
        if (_viewModel is null) return;

        var suggestions = _viewModel.GetTagSuggestionsForItem(_currentItem, query);
        box.ItemsSource = suggestions;
        box.IsSuggestionListOpen = openIfHasMatches && suggestions.Count > 0;
    }

    private void OnTopTagFlyoutOpening(object? sender, object e)
    {
        _isTopTagFlyoutOpen = true;
        RefreshCurrentItemLabelUi();

        _suppressTagSuggestTextChanged = true;
        TopTagSuggestBox.Text = string.Empty;
        _suppressTagSuggestTextChanged = false;

        if (UiScalingService.Instance.ShouldApplyTextScale && TopTagFlyout.Content is DependencyObject content)
        {
            UiScalingService.Instance.ApplyTextScaleToSubtree(content);
        }

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
        {
            TopTagSuggestBox.Focus(FocusState.Programmatic);
            RefreshTagSuggestBoxItems(TopTagSuggestBox, string.Empty, openIfHasMatches: true);
        });
    }

    private void OnTopTagFlyoutClosed(object? sender, object e)
    {
        _isTopTagFlyoutOpen = false;
        TopTagSuggestBox.IsSuggestionListOpen = false;
    }
}
