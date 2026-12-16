using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using SkyVault.App.Helpers;
using SkyVault.App.Services;
using SkyVault.Core.Models;

namespace SkyVault.App;

public sealed partial class MainWindow
{
    private DispatcherTimer? _toastTimer;

    public async Task ShowDiagnosticsLogDialogAsync(string? filterFileName = null)
    {
        if (RootGrid.XamlRoot is null) return;
        var dlg = new Views.Dialogs.DiagnosticsLogDialog(filterFileName)
        {
            XamlRoot = RootGrid.XamlRoot
        };
        UiScalingService.Instance.ApplyToDialog(dlg);
        await dlg.ShowAsync();
    }

    public async void OpenMediaViewer(
        UnifiedFootageItem item,
        UIElement? sourceThumbnailElement,
        IReadOnlyList<UnifiedFootageItem>? customPlaylist = null)
    {
        await MediaOverlay.OpenItemAsync(item, ViewModel, customPlaylist);
        if (UiScalingService.Instance.ShouldApplyTextScale)
        {
            UiScalingService.Instance.ApplyTextScaleToSubtree(MediaOverlay);
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
                UiScalingService.Instance.ApplyTextScaleToSubtree(MediaOverlay));
        }
    }

    private async void OnUpdatePillClicked(object sender, RoutedEventArgs e)
    {
        if (ViewModel.LatestUpdateInfo is { } info)
        {
            await ShowAppUpdateDialogAsync(info);
        }
    }

    public async Task ShowAppUpdateDialogAsync(SkyVault.Core.Services.AppUpdateCheckResult releaseInfo)
    {
        if (RootGrid.XamlRoot is null) return;
        var dlg = new Views.Dialogs.AppUpdateDialog(ViewModel, releaseInfo)
        {
            XamlRoot = RootGrid.XamlRoot
        };
        UiScalingService.Instance.ApplyToDialog(dlg);
        await dlg.ShowAsync();
    }

    private async void OnOpenFullChangelogFromCardClicked(object sender, RoutedEventArgs e)
    {
        await ShowChangelogDialogAsync();
    }

    public async Task ShowChangelogDialogAsync()
    {
        if (RootGrid.XamlRoot is null) return;
        var dlg = new Views.Dialogs.ChangelogDialog(ViewModel)
        {
            XamlRoot = RootGrid.XamlRoot
        };
        UiScalingService.Instance.ApplyToDialog(dlg);
        await dlg.ShowAsync();
    }

    private void OnMediaOverlayCloseRequested(object? sender, UnifiedFootageItem closedItem)
    {
        MediaOverlay.Visibility = Visibility.Collapsed;
    }

    public void ShowToast(string message)
    {
        AppToastMessageText.Text = message;
        CompositionMotionHelper.SetFloatingVisibleAnimated(
            AppToastCard,
            shouldShow: true,
            offsetX: 0f,
            offsetY: 18f,
            hiddenScale: 0.96f,
            enterDurationMs: 220,
            exitDurationMs: 160);
        if (UiScalingService.Instance.ShouldApplyTextScale)
        {
            UiScalingService.Instance.ApplyTextScaleToSubtree(AppToastCard);
        }

        _toastTimer?.Stop();
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.8) };
        _toastTimer.Tick += (_, _) => DismissToast();
        _toastTimer.Start();
    }

    private void OnDismissToastClicked(object sender, RoutedEventArgs e) => DismissToast();

    private void DismissToast()
    {
        _toastTimer?.Stop();
        CompositionMotionHelper.SetFloatingVisibleAnimated(
            AppToastCard,
            shouldShow: false,
            offsetX: 0f,
            offsetY: 16f,
            hiddenScale: 0.96f,
            enterDurationMs: 220,
            exitDurationMs: 160);
    }
}
