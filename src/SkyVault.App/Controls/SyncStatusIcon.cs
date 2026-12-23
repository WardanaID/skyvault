using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using SkyVault.Core.Localization;
using SkyVault.Core.Models;
using Windows.UI;

namespace SkyVault.App.Controls;

/// <summary>
/// Minimalist, pill-free floating vector sync indicator with soft dark halo drop-shadow.
/// Visual states:
/// - CloudOnly: Pure Cloud
/// - LocalOnly: Cloud with Cross (+ SD Card if on removable card)
/// - SyncedBoth (PC folder): Cloud with Checkmark
/// - SyncedBoth (SD Card): Cloud with Checkmark + SD Memory Card
/// - Staging / Queued / Uploading: Cloud with Upward Arrow
/// - Paused: Cloud with Pause Bars
/// - Error: Cloud with Exclamation
/// </summary>
public sealed class SyncStatusIcon : Grid
{
    private const string CloudOutlineSvg =
        "M 5.8,15.4 L 16.6,15.4 C 19.1,15.4 21.0,13.5 21.0,11.1 C 21.0,8.9 19.4,7.1 17.3,6.8 C 16.6,4.0 14.1,2.1 11.1,2.1 C 7.9,2.1 5.2,4.4 4.8,7.5 C 2.9,7.9 1.6,9.5 1.6,11.5 C 1.6,13.7 3.4,15.4 5.8,15.4 Z";

    private const string CheckGlyphSvg = "M 8.3,10.3 L 10.5,12.5 L 14.7,8.1";
    private const string CrossGlyphSvg = "M 9.2,8.3 L 13.6,12.7 M 13.6,8.3 L 9.2,12.7";
    private const string UpArrowGlyphSvg = "M 11.4,13.1 L 11.4,7.5 M 9.1,9.8 L 11.4,7.4 L 13.7,9.8";
    private const string PauseGlyphSvg = "M 10.0,8.3 L 10.0,12.5 M 12.8,8.3 L 12.8,12.5";
    private const string ErrorGlyphSvg = "M 11.4,7.6 L 11.4,11.0 M 11.4,13.0 L 11.4,13.3";

    private const string SdCardSvg =
        "M 2.3,2.2 L 8.4,2.2 L 11.4,5.2 L 11.4,14.7 C 11.4,15.1 11.1,15.4 10.7,15.4 L 2.3,15.4 C 1.9,15.4 1.6,15.1 1.6,14.7 L 1.6,2.9 C 1.6,2.5 1.9,2.2 2.3,2.2 Z M 4.2,4.6 L 4.2,7.2 M 6.3,4.6 L 6.3,7.2 M 8.4,5.0 L 8.4,7.2";

    private static readonly Brush ShadowStrokeBrush = new SolidColorBrush(Color.FromArgb(215, 2, 6, 23));
    private static readonly Brush CloudFillShadowBrush = new SolidColorBrush(Color.FromArgb(95, 2, 6, 23));
    private static readonly Brush PureWhiteBrush = new SolidColorBrush(Color.FromArgb(250, 248, 250, 252));
    private static readonly Brush EmeraldBrush = new SolidColorBrush(Color.FromArgb(255, 52, 211, 153));
    private static readonly Brush AmberBrush = new SolidColorBrush(Color.FromArgb(255, 251, 191, 36));
    private static readonly Brush SkyCyanBrush = new SolidColorBrush(Color.FromArgb(255, 56, 189, 248));
    private static readonly Brush SlateBrush = new SolidColorBrush(Color.FromArgb(245, 203, 213, 225));
    private static readonly Brush CoralRedBrush = new SolidColorBrush(Color.FromArgb(255, 248, 113, 113));

    public static readonly DependencyProperty StatusProperty = DependencyProperty.Register(
        nameof(Status),
        typeof(FootageSyncStatus),
        typeof(SyncStatusIcon),
        new PropertyMetadata(FootageSyncStatus.LocalOnly, OnVisualPropertyChanged));

    public static readonly DependencyProperty IsRemovableProperty = DependencyProperty.Register(
        nameof(IsRemovable),
        typeof(bool),
        typeof(SyncStatusIcon),
        new PropertyMetadata(false, OnVisualPropertyChanged));

    public static readonly DependencyProperty CloudEmailProperty = DependencyProperty.Register(
        nameof(CloudEmail),
        typeof(string),
        typeof(SyncStatusIcon),
        new PropertyMetadata(null, OnVisualPropertyChanged));

    public static readonly DependencyProperty CustomTooltipProperty = DependencyProperty.Register(
        nameof(CustomTooltip),
        typeof(string),
        typeof(SyncStatusIcon),
        new PropertyMetadata(null, OnVisualPropertyChanged));

    public FootageSyncStatus Status
    {
        get => (FootageSyncStatus)GetValue(StatusProperty);
        set => SetValue(StatusProperty, value);
    }

    public bool IsRemovable
    {
        get => (bool)GetValue(IsRemovableProperty);
        set => SetValue(IsRemovableProperty, value);
    }

    public string? CloudEmail
    {
        get => (string?)GetValue(CloudEmailProperty);
        set => SetValue(CloudEmailProperty, value);
    }

    public string? CustomTooltip
    {
        get => (string?)GetValue(CustomTooltipProperty);
        set => SetValue(CustomTooltipProperty, value);
    }

    private readonly StackPanel _row;
    private bool _hasBuiltVisual;
    private FootageSyncStatus _builtStatus;
    private bool _builtIsRemovable;
    private string? _lastTooltip;

    public SyncStatusIcon()
    {
        Height = 20;
        IsHitTestVisible = true;
        Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));

        _row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 3,
            VerticalAlignment = VerticalAlignment.Center
        };
        Children.Add(_row);
        Loaded += OnControlLoaded;
        Unloaded += OnControlUnloaded;
        RebuildVisual(forceGeometryRebuild: true);
    }

    private void OnControlLoaded(object sender, RoutedEventArgs e)
    {
        LocalizationService.Instance.PropertyChanged -= OnLocalizationChanged;
        LocalizationService.Instance.PropertyChanged += OnLocalizationChanged;
        RebuildVisual(forceGeometryRebuild: false);
    }

    private void OnControlUnloaded(object sender, RoutedEventArgs e)
    {
        LocalizationService.Instance.PropertyChanged -= OnLocalizationChanged;
    }

    private void OnLocalizationChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        DispatcherQueue?.TryEnqueue(() => RebuildVisual(forceGeometryRebuild: false));
    }

    private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SyncStatusIcon icon)
        {
            bool geometryMayHaveChanged = e.Property == StatusProperty || e.Property == IsRemovableProperty;
            icon.RebuildVisual(forceGeometryRebuild: geometryMayHaveChanged);
        }
    }

    private void RebuildVisual(bool forceGeometryRebuild)
    {
        var currentStatus = Status;
        var currentRemovable = IsRemovable;
        var (innerSvg, innerBrush, cloudBrush, showSd, tooltip) = ResolveVisualSpec(currentStatus, currentRemovable, CloudEmail);

        string effectiveTooltip = !string.IsNullOrWhiteSpace(CustomTooltip) ? CustomTooltip : tooltip;
        if (!string.Equals(_lastTooltip, effectiveTooltip, StringComparison.Ordinal))
        {
            _lastTooltip = effectiveTooltip;
            ToolTipService.SetToolTip(this, effectiveTooltip);
        }

        if (_hasBuiltVisual &&
            !forceGeometryRebuild &&
            _builtStatus == currentStatus &&
            _builtIsRemovable == currentRemovable)
        {
            return;
        }

        if (_hasBuiltVisual &&
            _builtStatus == currentStatus &&
            _builtIsRemovable == currentRemovable)
        {
            return;
        }

        _hasBuiltVisual = true;
        _builtStatus = currentStatus;
        _builtIsRemovable = currentRemovable;

        _row.Children.Clear();

        // 1. Cloud (+ inner symbol if any)
        var cloudHost = new Grid { Width = 23, Height = 18 };
        cloudHost.Children.Add(CreateShadowedPath(CloudOutlineSvg, cloudBrush, 1.65, fill: CloudFillShadowBrush));
        if (!string.IsNullOrEmpty(innerSvg))
        {
            cloudHost.Children.Add(CreateShadowedPath(innerSvg, innerBrush, 1.85, fill: null));
        }
        _row.Children.Add(cloudHost);

        // 2. Companion SD Memory Card icon when stored on removable SD card
        if (showSd)
        {
            var sdHost = new Grid { Width = 14, Height = 18 };
            sdHost.Children.Add(CreateShadowedPath(SdCardSvg, PureWhiteBrush, 1.55, fill: CloudFillShadowBrush));
            _row.Children.Add(sdHost);
        }
    }

    private static (string? InnerSvg, Brush InnerBrush, Brush CloudBrush, bool ShowSd, string Tooltip) ResolveVisualSpec(
        FootageSyncStatus status,
        bool isRemovable,
        string? email)
    {
        var loc = LocalizationService.Instance;
        string accountSuffix = !string.IsNullOrWhiteSpace(email) ? $" ({email})" : string.Empty;

        return status switch
        {
            FootageSyncStatus.CloudOnly => (
                null,
                PureWhiteBrush,
                PureWhiteBrush,
                false,
                loc.Format("SyncIconTipCloudOnlyFormat", accountSuffix)),

            FootageSyncStatus.SyncedBoth when isRemovable => (
                CheckGlyphSvg,
                EmeraldBrush,
                PureWhiteBrush,
                true,
                loc.Format("SyncIconTipSyncedSdFormat", accountSuffix)),

            FootageSyncStatus.SyncedBoth => (
                CheckGlyphSvg,
                EmeraldBrush,
                PureWhiteBrush,
                false,
                loc.Format("SyncIconTipSyncedPcFormat", accountSuffix)),

            FootageSyncStatus.LocalOnly => (
                CrossGlyphSvg,
                AmberBrush,
                PureWhiteBrush,
                isRemovable,
                isRemovable ? loc["SyncIconTipLocalSd"] : loc["SyncIconTipLocalPc"]),

            FootageSyncStatus.Staging or FootageSyncStatus.Queued or FootageSyncStatus.Uploading => (
                UpArrowGlyphSvg,
                SkyCyanBrush,
                SkyCyanBrush,
                isRemovable,
                loc["SyncIconTipSyncing"]),

            FootageSyncStatus.Paused => (
                PauseGlyphSvg,
                SlateBrush,
                SlateBrush,
                isRemovable,
                loc["SyncIconTipPaused"]),

            FootageSyncStatus.Error => (
                ErrorGlyphSvg,
                CoralRedBrush,
                CoralRedBrush,
                isRemovable,
                loc["SyncIconTipError"]),

            _ => (null, PureWhiteBrush, PureWhiteBrush, false, string.Empty)
        };
    }

    private static Grid CreateShadowedPath(string svgPath, Brush foreground, double strokeThickness, Brush? fill)
    {
        var layer = new Grid();

        var shadow = new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = ParseGeometry(svgPath),
            Stroke = ShadowStrokeBrush,
            StrokeThickness = strokeThickness + 1.9,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Fill = fill,
            RenderTransform = new TranslateTransform { X = 0, Y = 1.1 }
        };

        var main = new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = ParseGeometry(svgPath),
            Stroke = foreground,
            StrokeThickness = strokeThickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round
        };

        layer.Children.Add(shadow);
        layer.Children.Add(main);
        return layer;
    }

    private static Geometry ParseGeometry(string svg) =>
        (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), svg);
}
