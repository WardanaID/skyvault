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

        if (string.IsNullOrWhiteSpace(release.InstallerDownloadUrl) || string.IsNullOrWhiteSpace(release.ChecksumsDownloadUrl))
        {
            InstallNowBtnText.Text = loc["UpdateDlgDownloadFromReleaseBtn"];
        }
    }

    private void OnInstallNowClicked(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_release.InstallerDownloadUrl) || string.IsNullOrWhiteSpace(_release.ChecksumsDownloadUrl))
        {
            OpenUrlInBrowser(_release.HtmlReleaseUrl);
            Hide();
            return;
        }

        Hide();
        UpdateProgressWindow.ShowOrFocus(_viewModel, _release);
    }

    private void OnOpenReleasePageClicked(object sender, RoutedEventArgs e)
    {
        OpenUrlInBrowser(_release.HtmlReleaseUrl);
    }

    private void OnCancelClicked(object sender, RoutedEventArgs e)
    {
        Hide();
    }

    private static void OpenUrlInBrowser(string? url)
    {
        Helpers.NativeFileDialogs.OpenUrlOffThread(url);
    }
}
