using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SkyVault.App.Controls;
using SkyVault.App.ViewModels;

namespace SkyVault.App.Views.FlightMap;

public sealed partial class FlightMapPreviewCardControl : UserControl
{
    public MainViewModel ViewModel => App.ViewModel;

    public event TappedEventHandler? PlaySingleFootageTapped;
    public event RoutedEventHandler? PlaySingleFootageClicked;
    public event RoutedEventHandler? FocusSingleTrajectoryClicked;
    public event RoutedEventHandler? ReplaySingleAnimationClicked;
    public event RoutedEventHandler? ZoomClusterClicked;
    public event RoutedEventHandler? CyclePreviewCardPositionClicked;
    public event RoutedEventHandler? ClosePinnedPreviewClicked;
    public event PointerEventHandler? InteractiveHandPointerEntered;
    public event PointerEventHandler? InteractiveHandPointerExited;
    public event EventHandler<ScrollViewerViewChangedEventArgs>? ClusterItemsScrollViewChanged;
    public event RoutedEventHandler? ClusterLoadMoreClicked;

    internal StackPanel SingleFootagePanel => SingleFootagePreviewPanel;
    internal Grid SingleThumbHost => SingleThumbContainer;
    internal Image SingleThumbnail => SingleThumbnailImage;
    internal TextBlock SingleResolutionBadge => SingleResolutionBadgeText;
    internal SyncStatusIcon SingleSyncIcon => SingleSyncStatusIcon;
    internal Border SingleDurationBadge => SingleDurationPill;
    internal TextBlock SingleDurationLabel => SingleDurationText;
    internal TextBlock SingleFileNameLabel => SingleFileNameText;
    internal TextBlock SingleDateSizeLabel => SingleDateSizeText;
    internal TextBlock SingleLocationLabel => SingleLocationText;
    internal StackPanel SingleTrajectoryLoading => SingleTrajectoryLoadingPanel;
    internal Grid SingleTrajectoryStats => SingleTrajectoryStatsPanel;
    internal TextBlock SinglePathDistanceLabel => SinglePathDistanceText;
    internal TextBlock SingleMaxAltSep => SingleMaxAltSeparator;
    internal TextBlock SingleMaxAltLabel => SingleMaxAltText;
    internal TextBlock SingleNoTrajectoryLabel => SingleNoTrajectoryText;
    internal Button FocusSingleTrajectoryButton => FocusSingleTrajectoryBtn;

    internal StackPanel ClusterFootagePanel => ClusterFootagePreviewPanel;
    internal TextBlock ClusterLocationLabel => ClusterLocationText;
    internal TextBlock ClusterCountSubtitleLabel => ClusterCountSubtitleText;
    internal Button ZoomClusterButton => ZoomClusterBtn;
    internal StackPanel ClusterTrajectoryLoading => ClusterTrajectoryLoadingPanel;
    internal TextBlock ClusterTrajectorySummaryLabel => ClusterTrajectorySummaryText;
    internal ScrollViewer ClusterScrollViewer => ClusterItemsScrollViewer;
    internal StackPanel ClusterItemsContainer => ClusterItemsStack;
    internal Button ClusterLoadMoreButton => ClusterLoadMoreBtn;
    internal TextBlock ClusterLoadMoreLabel => ClusterLoadMoreText;

    public FlightMapPreviewCardControl()
    {
        InitializeComponent();
    }

    public void SetPinnedButtonsVisible(bool isPinned)
    {
        var vis = isPinned ? Visibility.Visible : Visibility.Collapsed;
        CloseSinglePinnedBtn.Visibility = vis;
        MoveSingleCardBtn.Visibility = vis;
        CloseClusterPinnedBtn.Visibility = vis;
        MoveClusterCardBtn.Visibility = vis;
    }

    public void ShowSingleTrajectoryLoading()
    {
        SingleTrajectoryLoadingPanel.Visibility = Visibility.Visible;
        SingleTrajectoryStatsPanel.Visibility = Visibility.Collapsed;
        SingleNoTrajectoryText.Visibility = Visibility.Collapsed;
    }

    private void OnPlaySingleFootageTapped(object sender, TappedRoutedEventArgs e) =>
        PlaySingleFootageTapped?.Invoke(sender, e);

    private void OnPlaySingleFootageClicked(object sender, RoutedEventArgs e) =>
        PlaySingleFootageClicked?.Invoke(sender, e);

    private void OnFocusSingleTrajectoryClicked(object sender, RoutedEventArgs e) =>
        FocusSingleTrajectoryClicked?.Invoke(sender, e);

    private void OnReplaySingleAnimationClicked(object sender, RoutedEventArgs e) =>
        ReplaySingleAnimationClicked?.Invoke(sender, e);

    private void OnZoomClusterClicked(object sender, RoutedEventArgs e) =>
        ZoomClusterClicked?.Invoke(sender, e);

    private void OnCyclePreviewCardPositionClicked(object sender, RoutedEventArgs e) =>
        CyclePreviewCardPositionClicked?.Invoke(sender, e);

    private void OnClosePinnedPreviewClicked(object sender, RoutedEventArgs e) =>
        ClosePinnedPreviewClicked?.Invoke(sender, e);

    private void OnInteractiveHandPointerEntered(object sender, PointerRoutedEventArgs e) =>
        InteractiveHandPointerEntered?.Invoke(sender, e);

    private void OnInteractiveHandPointerExited(object sender, PointerRoutedEventArgs e) =>
        InteractiveHandPointerExited?.Invoke(sender, e);

    private void OnClusterItemsScrollViewerViewChanged(object? sender, ScrollViewerViewChangedEventArgs e) =>
        ClusterItemsScrollViewChanged?.Invoke(sender, e);

    private void OnClusterLoadMoreClicked(object sender, RoutedEventArgs e) =>
        ClusterLoadMoreClicked?.Invoke(sender, e);
}
