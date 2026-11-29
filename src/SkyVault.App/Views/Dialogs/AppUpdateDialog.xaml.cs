using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SkyVault.App.ViewModels;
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

        ReleaseHeadlineText.Text = string.IsNullOrWhiteSpace(release.ReleaseTitle)
            ? $"SkyVault v{release.LatestVersion}"
            : release.ReleaseTitle;

        string pubDate = release.PublishedAtUtc.HasValue
            ? $"  |  Dirilis {release.PublishedAtUtc.Value.ToLocalTime():dd MMM yyyy}"
            : string.Empty;

        VersionTransitionText.Text = $"Terpasang: v{release.CurrentVersion}  ->  Terbaru: v{release.LatestVersion}{pubDate}";
        SizeBadgeText.Text = release.InstallerSizeBytes > 0
            ? UnifiedFootageItem.FormatBytes(release.InstallerSizeBytes)
            : "SHA-256 Verified";

        ReleaseNotesText.Text = string.IsNullOrWhiteSpace(release.ReleaseNotes)
            ? "Peningkatan stabilitas, optimasi performa sinkronisasi Google Drive, dan perbaikan antarmuka."
            : release.ReleaseNotes.Trim();

        ActiveUploadWarnBanner.Visibility = viewModel.HasActiveTransfers
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (string.IsNullOrWhiteSpace(release.InstallerDownloadUrl))
        {
            InstallNowBtnText.Text = "Unduh dari Halaman Rilis";
        }

        Closing += (_, e) =>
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

        _isDownloading = true;
        _downloadCts = new CancellationTokenSource();
        UpdateErrorText.Visibility = Visibility.Collapsed;
        ProgressContainer.Visibility = Visibility.Visible;
        InstallNowBtn.IsEnabled = false;
        OpenWebReleaseBtn.IsEnabled = false;
        CancelOrLaterBtn.Content = "Batalkan";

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
                    ? $"{UnifiedFootageItem.FormatBytes((long)snap.SpeedBytesPerSec)}/dtk ({snap.Percent:0}%)"
                    : $"{snap.Percent:0}%";
            });
        });

        try
        {
            string installerPath = await Task.Run(
                () => _viewModel.UpdateService.DownloadAndVerifyInstallerAsync(_release, progress, _downloadCts.Token),
                _downloadCts.Token);

            DownloadStageText.Text = "Memulai pemasangan otomatis & membuka ulang SkyVault...";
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
            CancelOrLaterBtn.Content = "Nanti Saja";
            _isDownloading = false;
        }
        catch (Exception ex)
        {
            ProgressContainer.Visibility = Visibility.Collapsed;
            UpdateErrorText.Text = $"Pembaruan gagal: {ex.Message}";
            UpdateErrorText.Visibility = Visibility.Visible;
            InstallNowBtn.IsEnabled = true;
            OpenWebReleaseBtn.IsEnabled = true;
            CancelOrLaterBtn.Content = "Tutup";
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
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch
        {
        }
    }
}
