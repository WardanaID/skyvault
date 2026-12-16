using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using SkyVault.App.Controls;
using SkyVault.App.Converters;
using SkyVault.App.Services;
using SkyVault.Core.Localization;
using SkyVault.Core.Models;
using Windows.Foundation;
using Windows.UI;

namespace SkyVault.App.Views;

public sealed partial class MediaViewerOverlay
{
    private static readonly SolidColorBrush TransparentBrush = new(Color.FromArgb(0, 0, 0, 0));

    private double _statusExpandedTextWidth;
    private bool _isStatusPillHovered;

    private void ApplyStatusPillAndStartMorph(UnifiedFootageItem item, LocalizationService loc)
    {
        _statusMorphTimer.Stop();
        _statusMorphStoryboard?.Stop();
        _isStatusPillHovered = false;

        bool isSynced = item.IsSyncedSafe || !string.IsNullOrWhiteSpace(item.CloudAccountEmail);

        StatusPillBorder.Background = (Brush)new SyncStatusToBadgeBrushConverter().Convert(item.SyncStatus, typeof(object), "", "");
        StatusPillIcon.Symbol = isSynced
            ? VaultSymbol.CloudCheckmark
            : (VaultSymbol)new SyncStatusToSymbolConverter().Convert(item.SyncStatus, typeof(VaultSymbol), "", "");

        string pillLabel = isSynced
            ? loc["ViewerStatusSynced"]
            : (string)new SyncStatusToLabelConverter().Convert(item.SyncStatus, typeof(string), "", "");
        StatusPillText.Text = pillLabel;

        string tooltip = !string.IsNullOrWhiteSpace(item.CloudAccountEmail)
            ? loc.Format("ViewerStatusSyncedTipFormat", item.CloudAccountEmail)
            : pillLabel;
        ToolTipService.SetToolTip(StatusPillBorder, tooltip);

        if (UiScalingService.Instance.ShouldApplyTextScale)
        {
            UiScalingService.Instance.ApplyTextScaleToSubtree(StatusPillBorder);
        }

        StatusPillText.Measure(new Size(double.PositiveInfinity, 26.0));
        _statusExpandedTextWidth = Math.Max(0.0, Math.Ceiling(StatusPillText.DesiredSize.Width) + 2.0);

        StatusPillTextClip.Width = _statusExpandedTextWidth;
        StatusPillText.Opacity = 1.0;

        if (_statusExpandedTextWidth > 0.5)
        {
            _statusMorphTimer.Interval = TimeSpan.FromMilliseconds(1850);
            _statusMorphTimer.Start();
        }
    }

    private void OnStatusPillTextClipSizeChanged(object sender, SizeChangedEventArgs e)
    {
        StatusPillTextClip.Clip = new RectangleGeometry
        {
            Rect = new Rect(0, 0, Math.Max(0.0, e.NewSize.Width), Math.Max(0.0, e.NewSize.Height))
        };
    }

    private void OnStatusMorphTimerTick(object? sender, object e)
    {
        _statusMorphTimer.Stop();
        if (!_isStatusPillHovered)
        {
            AnimateStatusPillMorph(collapseToIconOnly: true, durationMs: 320);
        }
    }

    private void OnStatusPillPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isStatusPillHovered = true;
        _statusMorphTimer.Stop();
        if (UiScalingService.Instance.ShouldApplyTextScale)
        {
            UiScalingService.Instance.ApplyTextScaleToSubtree(StatusPillBorder);
        }

        StatusPillText.Measure(new Size(double.PositiveInfinity, 26.0));
        _statusExpandedTextWidth = Math.Max(0.0, Math.Ceiling(StatusPillText.DesiredSize.Width) + 2.0);
        AnimateStatusPillMorph(collapseToIconOnly: false, durationMs: 220);
    }

    private void OnStatusPillPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isStatusPillHovered = false;
        _statusMorphTimer.Stop();
        _statusMorphTimer.Interval = TimeSpan.FromMilliseconds(650);
        _statusMorphTimer.Start();
    }

    private void AnimateStatusPillMorph(bool collapseToIconOnly, int durationMs)
    {
        if (!_isComponentInitialized || StatusPillTextClip is null || StatusPillText is null)
        {
            return;
        }

        _statusMorphStoryboard?.Stop();

        double currentW = double.IsNaN(StatusPillTextClip.Width)
            ? StatusPillTextClip.ActualWidth
            : StatusPillTextClip.Width;
        double targetW = collapseToIconOnly ? 0.0 : _statusExpandedTextWidth;
        double targetOpacity = collapseToIconOnly ? 0.0 : 1.0;

        if (Math.Abs(currentW - targetW) < 0.5 && Math.Abs(StatusPillText.Opacity - targetOpacity) < 0.02)
        {
            StatusPillTextClip.Width = targetW;
            StatusPillText.Opacity = targetOpacity;
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var sb = new Storyboard();

        var widthAnim = new DoubleAnimation
        {
            From = currentW,
            To = targetW,
            Duration = new Duration(TimeSpan.FromMilliseconds(durationMs)),
            EasingFunction = ease,
            EnableDependentAnimation = true
        };
        Storyboard.SetTarget(widthAnim, StatusPillTextClip);
        Storyboard.SetTargetProperty(widthAnim, "Width");

        var opacityAnim = new DoubleAnimation
        {
            From = StatusPillText.Opacity,
            To = targetOpacity,
            Duration = new Duration(TimeSpan.FromMilliseconds(Math.Max(140, durationMs - 60))),
            EasingFunction = ease
        };
        Storyboard.SetTarget(opacityAnim, StatusPillText);
        Storyboard.SetTargetProperty(opacityAnim, "Opacity");

        sb.Children.Add(widthAnim);
        sb.Children.Add(opacityAnim);
        _statusMorphStoryboard = sb;
        sb.Begin();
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
