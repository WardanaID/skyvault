using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SkyVault.App.Helpers;
using SkyVault.App.ViewModels;
using SkyVault.Core.Localization;
using Windows.ApplicationModel.DataTransfer;
using WinRT.Interop;

namespace SkyVault.App.Views.Dialogs;

public sealed partial class OAuthSetupWizardDialog : ContentDialog
{
    private readonly MainViewModel _viewModel;

    [GeneratedRegex(@"https://console\.developers\.google\.com/[^\s\]]+", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex ConsoleUrlRegex();

    public OAuthSetupWizardDialog(MainViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();

        var loc = LocalizationService.Instance;
        Title = loc["OAuthDlgTitle"];
        PrimaryButtonText = loc["OAuthDlgPrimaryBtn"];
        CloseButtonText = loc.Close;
        TipBannerText.Text = loc["OAuthDlgTipBanner"];
        ReqHeaderText.Text = loc["OAuthDlgReqHeader"];
        Step1Text.Text = loc["OAuthDlgStep1"];
        Step2Text.Text = loc["OAuthDlgStep2"];
        Step3Text.Text = loc["OAuthDlgStep3"];
        StatusFileText.Text = loc["OAuthDlgDropPrompt"];
        BrowseBtnText.Text = loc["OAuthDlgBrowseBtn"];
        DpapiNoticeText.Text = loc["OAuthDlgDpapiNotice"];
        EnableApiLinkBtn.Content = loc["OAuthDlgEnableApiLink"];

        if (_viewModel.AuthService.HasConfiguredCredentials())
        {
            StatusFileText.Text = loc["OAuthDlgAlreadyConfigured"];
        }
    }

    private void OnDropZoneDragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = DataPackageOperation.Copy;
    }

    private async void OnDropZoneDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var items = await e.DataView.GetStorageItemsAsync();
        var first = items.FirstOrDefault();
        if (first is not null && !string.IsNullOrWhiteSpace(first.Path))
        {
            await ImportFileAsync(first.Path);
        }
    }

    private async void OnBrowseJsonClicked(object sender, RoutedEventArgs e)
    {
        if (App.MainAppWindow is null) return;
        IntPtr hwnd = WindowNative.GetWindowHandle(App.MainAppWindow);
        string? jsonPath = NativeFileDialogs.PickJsonFile(hwnd, LocalizationService.Instance["OAuthDlgPickJsonTitle"]);
        if (!string.IsNullOrWhiteSpace(jsonPath))
        {
            await ImportFileAsync(jsonPath);
        }
    }

    private async Task ImportFileAsync(string path)
    {
        try
        {
            ErrorText.Visibility = Visibility.Collapsed;
            EnableApiLinkBtn.Visibility = Visibility.Collapsed;
            await Task.Run(() => _viewModel.AuthService.ImportCredentialsJsonAsync(path));
            StatusFileText.Text = LocalizationService.Instance.Format("OAuthDlgImportedFormat", Path.GetFileName(path));
        }
        catch (Exception ex)
        {
            ErrorText.Text = ex.Message;
            ErrorText.Visibility = Visibility.Visible;
        }
    }

    private async void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var deferral = args.GetDeferral();
        var loc = LocalizationService.Instance;
        try
        {
            if (!_viewModel.AuthService.HasConfiguredCredentials())
            {
                args.Cancel = true;
                ErrorText.Text = loc["OAuthDlgImportFirstError"];
                ErrorText.Visibility = Visibility.Visible;
                return;
            }

            var account = await Task.Run(() => _viewModel.AuthService.ConnectNewAccountAsync());
            // Clean up legacy sv_ remote entry if an Rclone account was seamlessly upgraded in-place
            _viewModel.RcloneService.RemoveRemoteFromConfig($"sv_{account.AccountId}");

            await _viewModel.ReloadAccountsAsync();
            _ = Task.Run(async () =>
            {
                try
                {
                    int indexed = await _viewModel.SyncCloudIndexForAccountAsync(account).ConfigureAwait(false);
                    await _viewModel.ReloadAccountsAsync().ConfigureAwait(false);
                    await _viewModel.ScanAllSourcesAndRebuildTimelineAsync().ConfigureAwait(false);
                    _viewModel.RaiseToast(loc.Format("OAuthDlgActiveToastFormat", account.Email, indexed));
                }
                catch (Exception syncEx)
                {
                    SkyVault.Core.Services.AppDiagnosticsLogger.LogError("AuthSync", $"Failed to sync initial index for {account.Email}", ex: syncEx);
                    _viewModel.RaiseToast(loc.Format("OAuthDlgSyncErrorToastFormat", account.Email, syncEx.Message));
                }
            });
            _viewModel.RaiseToast(loc.Format("OAuthDlgSwitchedToastFormat", account.Email));
        }
        catch (Exception ex)
        {
            args.Cancel = true;
            ErrorText.Text = loc.Format("OAuthDlgLoginFailedFormat", ex.Message);
            ErrorText.Visibility = Visibility.Visible;

            var urlMatch = ConsoleUrlRegex().Match(ex.Message);
            if (urlMatch.Success && Uri.TryCreate(urlMatch.Value, UriKind.Absolute, out var enableUri))
            {
                EnableApiLinkBtn.NavigateUri = enableUri;
                EnableApiLinkBtn.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            deferral.Complete();
        }
    }
}
