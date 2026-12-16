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
public sealed partial class UiScalingService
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
}
