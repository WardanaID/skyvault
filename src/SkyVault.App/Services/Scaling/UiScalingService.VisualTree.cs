using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SkyVault.App.Controls;
using SkyVault.Core.Services;

namespace SkyVault.App.Services;

public sealed partial class UiScalingService
{
    private void ApplyTextScaleRecursive(DependencyObject node, double factor, int effectivePercent, bool isIdentity)
    {
        // Never scale vector/glyph icons!
        if (node is IconElement)
        {
            return;
        }

        // MarkdownTextView manages its own internal rich typography & line heights directly.
        if (node is MarkdownTextView mdView)
        {
            mdView.RefreshTextScale();
            return;
        }

        // Editable text controls own their internal placeholder & text surface; scale the control once and stop recursing.
        if (node is TextBox or PasswordBox or RichEditBox)
        {
            ApplyFontSizeToControl((Control)node, factor, isIdentity);
            return;
        }

        if (node is TextBlock tb)
        {
            if (!IsIconFontFamily(tb.FontFamily))
            {
                ApplyFontSizeToTextBlock(tb, factor, isIdentity);
            }
            return;
        }

        if (node is RichTextBlock rtb)
        {
            ApplyFontSizeToRichTextBlock(rtb, factor, isIdentity);
            return;
        }

        // Hook dynamic / virtualized / popup-hosting containers once so newly realized items inherit current text scale.
        HookDynamicContainerOnce(node);

        int childCount = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < childCount; i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            ApplyTextScaleRecursive(child, factor, effectivePercent, isIdentity);
        }
    }

    private void HookDynamicContainerOnce(DependencyObject node)
    {
        if (node is ListViewBase listView)
        {
            if (!_hookedElements.TryGetValue(listView, out _))
            {
                _hookedElements.Add(listView, HookMarker.Shared);
                listView.ContainerContentChanging += OnListViewContainerContentChanging;
            }
        }
        else if (node is ItemsRepeater repeater)
        {
            if (!_hookedElements.TryGetValue(repeater, out _))
            {
                _hookedElements.Add(repeater, HookMarker.Shared);
                repeater.ElementPrepared += OnItemsRepeaterElementPrepared;
            }
        }
        else if (node is ComboBox combo)
        {
            if (!_hookedElements.TryGetValue(combo, out _))
            {
                _hookedElements.Add(combo, HookMarker.Shared);
                combo.DropDownOpened += OnComboBoxDropDownOpened;
                combo.SelectionChanged += OnComboBoxSelectionChanged;
            }
        }
        else if (node is Frame frame)
        {
            if (!_hookedElements.TryGetValue(frame, out _))
            {
                _hookedElements.Add(frame, HookMarker.Shared);
                frame.Navigated += OnFrameNavigated;
            }
        }
    }

    private void OnListViewContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.ItemContainer is null)
        {
            return;
        }

        if (_textScalePercent == UiScalingPolicy.DefaultTextScalePercent && !_everUsedNonDefaultTextScale)
        {
            return;
        }

        var container = args.ItemContainer;
        ApplyTextScaleToSubtree(container);
        container.DispatcherQueue?.TryEnqueue(DispatcherQueuePriority.Normal, () => ApplyTextScaleToSubtree(container));
    }

    private void OnItemsRepeaterElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is null)
        {
            return;
        }

        if (_textScalePercent == UiScalingPolicy.DefaultTextScalePercent && !_everUsedNonDefaultTextScale)
        {
            return;
        }

        var element = args.Element;
        ApplyTextScaleToSubtree(element);
        element.DispatcherQueue?.TryEnqueue(DispatcherQueuePriority.Normal, () => ApplyTextScaleToSubtree(element));
    }

    private void OnComboBoxDropDownOpened(object? sender, object e)
    {
        if (sender is not ComboBox combo || combo.XamlRoot is null)
        {
            return;
        }

        // Popups live in PopupRoot outside UiScaleHostPanel, so scale popup text by UiScaleFactor * TextScaleFactor
        // to visually match the ComboBox closed face inside the scaled window.
        double popupEffectiveTextFactor = Math.Clamp(UiScaleFactor * TextScaleFactor, 0.5, 4.0);
        var xamlRoot = combo.XamlRoot;

        combo.DispatcherQueue?.TryEnqueue(DispatcherQueuePriority.Normal, () =>
        {
            try
            {
                var popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot);
                foreach (var popup in popups)
                {
                    if (popup.Child is not null && popup.Child is not ContentDialog)
                    {
                        ApplyTextScaleToSubtree(popup.Child, overrideFactor: popupEffectiveTextFactor);
                    }
                }
            }
            catch
            {
            }
        });
    }

    private void OnComboBoxSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox combo ||
            (_textScalePercent == UiScalingPolicy.DefaultTextScalePercent && !_everUsedNonDefaultTextScale))
        {
            return;
        }

        combo.DispatcherQueue?.TryEnqueue(DispatcherQueuePriority.Normal, () => ApplyTextScaleToSubtree(combo));
    }

    private void OnFrameNavigated(object sender, Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        if (e.Content is FrameworkElement page)
        {
            void ApplyOnPage()
            {
                ApplyTextScaleToSubtree(page);
                page.DispatcherQueue?.TryEnqueue(DispatcherQueuePriority.Normal, () => ApplyTextScaleToSubtree(page));
            }

            if (page.IsLoaded)
            {
                ApplyOnPage();
            }
            else
            {
                RoutedEventHandler? handler = null;
                handler = (_, _) =>
                {
                    page.Loaded -= handler;
                    ApplyOnPage();
                };
                page.Loaded += handler;
            }
        }
    }

    private void ApplyFontSizeToTextBlock(TextBlock tb, double factor, bool isIdentity)
    {
        if (!_baselines.TryGetValue(tb, out var baseline))
        {
            if (isIdentity)
            {
                return;
            }

            bool hasLocalFont = tb.ReadLocalValue(TextBlock.FontSizeProperty) != DependencyProperty.UnsetValue;
            bool hasLocalLineHeight = tb.ReadLocalValue(TextBlock.LineHeightProperty) != DependencyProperty.UnsetValue;
            baseline = new FontBaseline
            {
                OriginalFontSize = tb.FontSize > 0 ? tb.FontSize : 14.0,
                HasOriginalLocalFontSize = hasLocalFont,
                OriginalLineHeight = tb.LineHeight > 0 ? tb.LineHeight : 0.0,
                HasOriginalLocalLineHeight = hasLocalLineHeight
            };
            _baselines.Add(tb, baseline);
        }

        if (isIdentity)
        {
            if (baseline.HasOriginalLocalFontSize)
            {
                tb.FontSize = baseline.OriginalFontSize;
            }
            else
            {
                tb.ClearValue(TextBlock.FontSizeProperty);
            }

            if (baseline.HasOriginalLocalLineHeight)
            {
                tb.LineHeight = baseline.OriginalLineHeight;
            }
            else if (tb.ReadLocalValue(TextBlock.LineHeightProperty) != DependencyProperty.UnsetValue)
            {
                tb.ClearValue(TextBlock.LineHeightProperty);
            }
            return;
        }

        tb.FontSize = Math.Clamp(Math.Round(baseline.OriginalFontSize * factor, 2), UiScalingPolicy.MinScaledFontSize, UiScalingPolicy.MaxScaledFontSize);
        if (baseline.OriginalLineHeight > 0)
        {
            tb.LineHeight = Math.Clamp(Math.Round(baseline.OriginalLineHeight * factor, 2), 8.0, 144.0);
        }
    }

    private void ApplyFontSizeToRichTextBlock(RichTextBlock rtb, double factor, bool isIdentity)
    {
        if (!_baselines.TryGetValue(rtb, out var baseline))
        {
            if (isIdentity)
            {
                return;
            }

            bool hasLocalFont = rtb.ReadLocalValue(RichTextBlock.FontSizeProperty) != DependencyProperty.UnsetValue;
            bool hasLocalLineHeight = rtb.ReadLocalValue(RichTextBlock.LineHeightProperty) != DependencyProperty.UnsetValue;
            baseline = new FontBaseline
            {
                OriginalFontSize = rtb.FontSize > 0 ? rtb.FontSize : 14.0,
                HasOriginalLocalFontSize = hasLocalFont,
                OriginalLineHeight = rtb.LineHeight > 0 ? rtb.LineHeight : 0.0,
                HasOriginalLocalLineHeight = hasLocalLineHeight
            };
            _baselines.Add(rtb, baseline);
        }

        if (isIdentity)
        {
            if (baseline.HasOriginalLocalFontSize)
            {
                rtb.FontSize = baseline.OriginalFontSize;
            }
            else
            {
                rtb.ClearValue(RichTextBlock.FontSizeProperty);
            }

            if (baseline.HasOriginalLocalLineHeight)
            {
                rtb.LineHeight = baseline.OriginalLineHeight;
            }
            else if (rtb.ReadLocalValue(RichTextBlock.LineHeightProperty) != DependencyProperty.UnsetValue)
            {
                rtb.ClearValue(RichTextBlock.LineHeightProperty);
            }
            return;
        }

        rtb.FontSize = Math.Clamp(Math.Round(baseline.OriginalFontSize * factor, 2), UiScalingPolicy.MinScaledFontSize, UiScalingPolicy.MaxScaledFontSize);
        if (baseline.OriginalLineHeight > 0)
        {
            rtb.LineHeight = Math.Clamp(Math.Round(baseline.OriginalLineHeight * factor, 2), 8.0, 144.0);
        }
    }

    private void ApplyFontSizeToControl(Control control, double factor, bool isIdentity)
    {
        if (!_baselines.TryGetValue(control, out var baseline))
        {
            if (isIdentity)
            {
                return;
            }

            bool hasLocalFont = control.ReadLocalValue(Control.FontSizeProperty) != DependencyProperty.UnsetValue;
            baseline = new FontBaseline
            {
                OriginalFontSize = control.FontSize > 0 ? control.FontSize : 14.0,
                HasOriginalLocalFontSize = hasLocalFont,
                OriginalLineHeight = 0.0,
                HasOriginalLocalLineHeight = false
            };
            _baselines.Add(control, baseline);
        }

        if (isIdentity)
        {
            if (baseline.HasOriginalLocalFontSize)
            {
                control.FontSize = baseline.OriginalFontSize;
            }
            else
            {
                control.ClearValue(Control.FontSizeProperty);
            }
            return;
        }

        control.FontSize = Math.Clamp(Math.Round(baseline.OriginalFontSize * factor, 2), UiScalingPolicy.MinScaledFontSize, UiScalingPolicy.MaxScaledFontSize);
    }

    private static bool IsIconFontFamily(FontFamily? fontFamily)
    {
        string? source = fontFamily?.Source;
        if (string.IsNullOrWhiteSpace(source))
        {
            return false;
        }

        return source.Contains("Segoe Fluent Icons", StringComparison.OrdinalIgnoreCase) ||
               source.Contains("Segoe MDL2 Assets", StringComparison.OrdinalIgnoreCase) ||
               source.Contains("Symbol", StringComparison.OrdinalIgnoreCase);
    }

    private static FrameworkElement? FindDescendantByName(DependencyObject root, string targetName)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement fe && string.Equals(fe.Name, targetName, StringComparison.Ordinal))
            {
                return fe;
            }

            var nested = FindDescendantByName(child, targetName);
            if (nested is not null)
            {
                return nested;
            }
        }
        return null;
    }
}
