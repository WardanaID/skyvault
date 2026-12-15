using System.Runtime.CompilerServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SkyVault.App.Controls;
using SkyVault.Core.Services;
using Windows.Foundation;

namespace SkyVault.App.Services;

/// <summary>
/// Centralized coordinator for SkyVault's UI scaling (75%–200%, 25% steps) and
/// independent text size scaling (75%–200%, 5% steps).
/// Records each leaf text element's original unscaled font size via weak references so repeated
/// scale changes are strictly idempotent (zero compounding drift and zero memory leaks).
/// </summary>
public sealed class UiScalingService
{
    public static UiScalingService Instance { get; } = new();

    private sealed class FontBaseline
    {
        public required double OriginalFontSize { get; init; }
        public required bool HasOriginalLocalFontSize { get; init; }
        public required double OriginalLineHeight { get; init; }
        public required bool HasOriginalLocalLineHeight { get; init; }
    }

    private sealed class HookMarker
    {
        public static readonly HookMarker Shared = new();
    }

    private sealed class DialogScaleState
    {
        public ScaleTransform Transform { get; } = new() { ScaleX = 1.0, ScaleY = 1.0 };
        public bool SizeHooked { get; set; }
    }

    private readonly ConditionalWeakTable<DependencyObject, FontBaseline> _baselines = new();
    private readonly ConditionalWeakTable<DependencyObject, HookMarker> _hookedElements = new();
    private readonly ConditionalWeakTable<ContentDialog, DialogScaleState> _dialogStates = new();

    private int _uiScalePercent = UiScalingPolicy.DefaultUiScalePercent;
    private int _textScalePercent = UiScalingPolicy.DefaultTextScalePercent;
    private bool _everUsedNonDefaultTextScale;

    public int UiScalePercent => _uiScalePercent;
    public int TextScalePercent => _textScalePercent;
    public double UiScaleFactor => UiScalingPolicy.ToUiScaleFactor(_uiScalePercent);
    public double TextScaleFactor => UiScalingPolicy.ToTextScaleFactor(_textScalePercent);
    public bool ShouldApplyTextScale => _textScalePercent != UiScalingPolicy.DefaultTextScalePercent || _everUsedNonDefaultTextScale;

    public event EventHandler? ScaleChanged;

    public bool UpdateScale(int uiScalePercent, int textScalePercent)
    {
        int normalizedUi = UiScalingPolicy.NormalizeUiScalePercent(uiScalePercent);
        int normalizedText = UiScalingPolicy.NormalizeTextScalePercent(textScalePercent);

        if (normalizedText != UiScalingPolicy.DefaultTextScalePercent)
        {
            _everUsedNonDefaultTextScale = true;
        }

        bool changed = normalizedUi != _uiScalePercent || normalizedText != _textScalePercent;
        _uiScalePercent = normalizedUi;
        _textScalePercent = normalizedText;

        if (changed)
        {
            ScaleChanged?.Invoke(this, EventArgs.Empty);
        }

        return changed;
    }

    public double ScaleFontSize(double baseFontSize) =>
        UiScalingPolicy.ComputeScaledFontSize(baseFontSize, _textScalePercent);

    /// <summary>
    /// Walks the visual tree from <paramref name="root"/> and applies text scaling cleanly to all
    /// leaf text elements (<see cref="TextBlock"/>, <see cref="RichTextBlock"/>, <see cref="TextBox"/>,
    /// <see cref="PasswordBox"/>, <see cref="RichEditBox"/>, and <see cref="MarkdownTextView"/>) while
    /// skipping icon glyphs (<see cref="IconElement"/> and symbol font families) and automatically hooking
    /// dynamic containers (<see cref="ListViewBase"/>, <see cref="ItemsRepeater"/>, <see cref="ComboBox"/>, <see cref="Frame"/>).
    /// </summary>
    public void ApplyTextScaleToSubtree(DependencyObject? root, double? overrideFactor = null)
    {
        if (root is null)
        {
            return;
        }

        double factor = overrideFactor ?? TextScaleFactor;
        int effectivePercent = (int)Math.Round(Math.Clamp(factor * 100.0, 50.0, 400.0));
        bool isIdentity = Math.Abs(factor - 1.0) < 0.0005;

        ApplyTextScaleRecursive(root, factor, effectivePercent, isIdentity);
    }

    /// <summary>
    /// Applies current UI scaling and text scaling to a WinUI 3 <see cref="ContentDialog"/> hosted in PopupRoot.
    /// Scales only the dialog's inner <c>BackgroundElement</c> card (leaving the full-window smoke backdrop intact)
    /// and clamps scale to the available window size so action buttons are never clipped off-screen.
    /// </summary>
    public void ApplyToDialog(ContentDialog dialog)
    {
        if (dialog is null)
        {
            return;
        }

        if (App.MainAppWindow?.Content is FrameworkElement mainRoot)
        {
            dialog.RequestedTheme = mainRoot.ActualTheme;
        }

        if (_hookedElements.TryGetValue(dialog, out _))
        {
            RefreshDialogScaling(dialog);
            return;
        }

        _hookedElements.Add(dialog, HookMarker.Shared);

        dialog.Opened += (s, _) =>
        {
            if (s is ContentDialog dlg)
            {
                RefreshDialogScaling(dlg);
                dlg.DispatcherQueue?.TryEnqueue(DispatcherQueuePriority.Normal, () => RefreshDialogScaling(dlg));
            }
        };

        if (dialog.Content is DependencyObject contentRoot)
        {
            ApplyTextScaleToSubtree(contentRoot);
        }
    }

    private void RefreshDialogScaling(ContentDialog dialog)
    {
        ApplyTextScaleToSubtree(dialog);

        var bgElement = FindDescendantByName(dialog, "BackgroundElement");
        if (bgElement is null)
        {
            return;
        }

        var state = _dialogStates.GetOrCreateValue(dialog);
        if (!state.SizeHooked)
        {
            state.SizeHooked = true;
            bgElement.SizeChanged += (_, _) => UpdateDialogCardTransform(dialog, bgElement, state);
        }

        UpdateDialogCardTransform(dialog, bgElement, state);
    }

    private void UpdateDialogCardTransform(ContentDialog dialog, FrameworkElement bgElement, DialogScaleState state)
    {
        double desiredScale = UiScaleFactor;
        double appliedScale = desiredScale;

        if (desiredScale > 1.0 && dialog.XamlRoot is { } xamlRoot)
        {
            double availW = Math.Max(200.0, xamlRoot.Size.Width - 36.0);
            double availH = Math.Max(200.0, xamlRoot.Size.Height - 36.0);
            double cardW = bgElement.ActualWidth > 10.0 ? bgElement.ActualWidth : bgElement.DesiredSize.Width;
            double cardH = bgElement.ActualHeight > 10.0 ? bgElement.ActualHeight : bgElement.DesiredSize.Height;

            if (cardW > 10.0 && cardH > 10.0)
            {
                double maxFitScale = Math.Min(availW / cardW, availH / cardH);
                appliedScale = Math.Min(desiredScale, Math.Max(1.0, maxFitScale));
            }
        }

        if (Math.Abs(appliedScale - 1.0) < 0.005)
        {
            if (ReferenceEquals(bgElement.RenderTransform, state.Transform))
            {
                bgElement.RenderTransform = null;
            }
            return;
        }

        bgElement.RenderTransformOrigin = new Point(0.5, 0.5);
        state.Transform.ScaleX = appliedScale;
        state.Transform.ScaleY = appliedScale;
        if (!ReferenceEquals(bgElement.RenderTransform, state.Transform))
        {
            bgElement.RenderTransform = state.Transform;
        }
    }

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
