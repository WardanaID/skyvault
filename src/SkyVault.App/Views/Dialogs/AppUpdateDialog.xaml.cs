using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SkyVault.App.ViewModels;
using SkyVault.Core.Localization;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.App.Views.Dialogs;

public sealed partial class AppUpdateDialog : ContentDialog
{
    private readonly MainViewModel _viewModel;
    private readonly AppUpdateCheckResult _release;
    private CancellationTokenSource? _downloadCts;
    private bool _isDownloading;

    public AppUpdateDialog(MainViewModel viewModel, AppUpdateCheckResult release)
    {
        _viewModel = viewModel;
        _release = release;
        InitializeComponent();

        var loc = LocalizationService.Instance;
        Title = loc["UpdateDlgTitle"];
        ReleaseNotesLabelText.Text = loc["UpdateDlgReleaseNotesLabel"];
        ActiveUploadWarnText.Text = loc["UpdateDlgActiveTransferWarn"];
        InstallNowBtnText.Text = loc["UpdateDlgInstallBtn"];
        CancelOrLaterBtn.Content = loc["UpdateDlgLaterBtn"];

        ReleaseHeadlineText.Text = string.IsNullOrWhiteSpace(release.ReleaseTitle)
            ? $"SkyVault v{release.LatestVersion}"
            : release.ReleaseTitle;

        string pubDate = release.PublishedAtUtc.HasValue
            ? loc.Format("UpdateDlgPublishedPrefixFormat", release.PublishedAtUtc.Value.ToLocalTime().ToString("dd MMM yyyy", loc.CurrentCulture))
            : string.Empty;

        VersionTransitionText.Text = loc.Format("UpdateDlgVersionTransitionFormat", release.CurrentVersion, release.LatestVersion, pubDate);
        SizeBadgeText.Text = release.InstallerSizeBytes > 0
            ? UnifiedFootageItem.FormatBytes(release.InstallerSizeBytes)
            : "SHA-256 Verified";

        ReleaseNotesMarkdown.Markdown = string.IsNullOrWhiteSpace(release.ReleaseNotes)
            ? loc["UpdateDlgDefaultNotes"]
            : release.ReleaseNotes.Trim();

        ActiveUploadWarnBanner.Visibility = viewModel.HasActiveTransfers
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (string.IsNullOrWhiteSpace(release.InstallerDownloadUrl))
        {
            InstallNowBtnText.Text = loc["UpdateDlgDownloadFromReleaseBtn"];
        }

        Closing += (_, _) =>
        {
            if (_isDownloading)
            {
                _downloadCts?.Cancel();
            }
        };
    }

    private async void OnInstallNowClicked(object sender, RoutedEventArgs e)
    {
        if (_isDownloading) return;

        if (string.IsNullOrWhiteSpace(_release.InstallerDownloadUrl))
        {
            OpenUrlInBrowser(_release.HtmlReleaseUrl);
            Hide();
            return;
        }

        var loc = LocalizationService.Instance;
        _isDownloading = true;
        _downloadCts = new CancellationTokenSource();
        UpdateErrorText.Visibility = Visibility.Collapsed;
        ProgressContainer.Visibility = Visibility.Visible;
        InstallNowBtn.IsEnabled = false;
        OpenWebReleaseBtn.IsEnabled = false;
        CancelOrLaterBtn.Content = loc.Cancel;

        var progress = new Progress<UpdateDownloadProgress>(snap =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                DownloadStageText.Text = snap.StageText;
                DownloadProgressBar.IsIndeterminate = snap.TotalBytes <= 0;
                if (snap.TotalBytes > 0)
                {
                    DownloadProgressBar.Value = snap.Percent;
                }
                DownloadSpeedText.Text = snap.SpeedBytesPerSec > 1024
                    ? $"{UnifiedFootageItem.FormatBytes((long)snap.SpeedBytesPerSec)}/s ({snap.Percent:0}%)"
                    : $"{snap.Percent:0}%";
            });
        });

        try
        {
            string installerPath = await Task.Run(
                () => _viewModel.UpdateService.DownloadAndVerifyInstallerAsync(_release, progress, _downloadCts.Token),
                _downloadCts.Token);

            DownloadStageText.Text = loc["UpdateDlgApplying"];
            DownloadProgressBar.IsIndeterminate = true;
            await Task.Delay(350);

            int currentPid = Environment.ProcessId;
            _viewModel.UpdateService.LaunchSilentUpdaterAndScheduleRestart(installerPath, currentPid);

            // Cleanly stop active workers and exit so Inno Setup overwrites files with zero locks
            _viewModel.StopAllTransfersForExit();
            App.IsExplicitExitRequested = true;
            (Application.Current as App)?.CleanupServices();
            Hide();
            App.MainAppWindow?.Close();
            Application.Current.Exit();
        }
        catch (OperationCanceledException)
        {
            ProgressContainer.Visibility = Visibility.Collapsed;
            InstallNowBtn.IsEnabled = true;
            OpenWebReleaseBtn.IsEnabled = true;
            CancelOrLaterBtn.Content = loc["UpdateDlgLaterBtn"];
            _isDownloading = false;
        }
        catch (Exception ex)
        {
            ProgressContainer.Visibility = Visibility.Collapsed;
            UpdateErrorText.Text = loc.Format("UpdateDlgFailedFormat", ex.Message);
            UpdateErrorText.Visibility = Visibility.Visible;
            InstallNowBtn.IsEnabled = true;
            OpenWebReleaseBtn.IsEnabled = true;
            CancelOrLaterBtn.Content = loc.Close;
            _isDownloading = false;
        }
    }

    private void OnOpenReleasePageClicked(object sender, RoutedEventArgs e)
    {
        OpenUrlInBrowser(_release.HtmlReleaseUrl);
    }

    private void OnCancelClicked(object sender, RoutedEventArgs e)
    {
        if (_isDownloading)
        {
            _downloadCts?.Cancel();
            return;
        }
        Hide();
    }

    private static void OpenUrlInBrowser(string? url)
    {
        Helpers.NativeFileDialogs.OpenUrlOffThread(url);
    }
}
