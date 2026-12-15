using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SkyVault.App.Services;
using SkyVault.App.ViewModels;
using SkyVault.App.Views.Dialogs;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.App.Views;

public sealed partial class AccountsPage : Page
{
    public MainViewModel ViewModel => App.ViewModel;

    public AccountsPage()
    {
        InitializeComponent();
    }

    private async void OnOneClickRcloneConnectClicked(object sender, RoutedEventArgs e)
    {
        OneClickConnectBtn.IsEnabled = false;
        EmptyOneClickConnectBtn.IsEnabled = false;
        ConnectingBanner.Visibility = Visibility.Visible;
        ConnectingStatusText.Text = ViewModel.Loc["AccountsOpeningBrowser"];

        try
        {
            // Returns in <0.3s right after browser redirect!
            var account = await Task.Run(() => ViewModel.RcloneService.ConnectAccountOneClickAsync());
            await ViewModel.ReloadAccountsAsync();

            // Immediately dismiss login spinner so UI feels instant!
            ConnectingBanner.Visibility = Visibility.Collapsed;
            OneClickConnectBtn.IsEnabled = true;
            EmptyOneClickConnectBtn.IsEnabled = true;
            ViewModel.RaiseToast(ViewModel.Loc.Format("ToastAccountConnectedIndexingFormat", account.Email));

            // Run initial cloud index asynchronously without blocking UI
            _ = Task.Run(async () =>
            {
                try
                {
                    int indexedCount = await ViewModel.SyncCloudIndexForAccountAsync(account).ConfigureAwait(false);
                    await ViewModel.ReloadAccountsAsync().ConfigureAwait(false);
                    await ViewModel.ScanAllSourcesAndRebuildTimelineAsync().ConfigureAwait(false);
                    ViewModel.RaiseToast(ViewModel.Loc.Format("ToastAccountIndexReadyFormat", account.Email, indexedCount));
                }
                catch (Exception syncEx)
                {
                    ViewModel.RaiseToast(ViewModel.Loc.Format("ToastAccountIndexDelayedFormat", account.Email, syncEx.Message));
                }
            });
        }
        catch (Exception ex)
        {
            ConnectingBanner.Visibility = Visibility.Collapsed;
            OneClickConnectBtn.IsEnabled = true;
            EmptyOneClickConnectBtn.IsEnabled = true;
            ViewModel.RaiseToast(ViewModel.Loc.Format("ToastOneClickLoginFailedFormat", ex.Message));
        }
    }

    private async void OnOpenOAuthWizardClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new OAuthSetupWizardDialog(ViewModel) { XamlRoot = XamlRoot };
        UiScalingService.Instance.ApplyToDialog(dialog);
        await dialog.ShowAsync();
    }

    private async void OnSetActiveAccountClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is GoogleAccountProfile acc)
        {
            await Task.Run(() => ViewModel.Database.SetActiveAccountAsync(acc.AccountId));
            await ViewModel.ReloadAccountsAsync();
            ViewModel.RaiseToast(ViewModel.Loc.Format("ToastActiveAccountSetFormat", acc.Email));
        }
    }

    private async void OnSyncAccountIndexClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not GoogleAccountProfile acc) return;

        btn.IsEnabled = false;
        ConnectingBanner.Visibility = Visibility.Visible;
        ConnectingStatusText.Text = ViewModel.Loc.Format("AccountsSyncingIndexFormat", acc.Email);

        try
        {
            var progress = new Progress<string>(msg => ConnectingStatusText.Text = msg);
            int count = await Task.Run(() => ViewModel.SyncCloudIndexForAccountAsync(acc, progress));
            await ViewModel.ReloadAccountsAsync();
            _ = Task.Run(ViewModel.ScanAllSourcesAndRebuildTimelineAsync);
            ViewModel.RaiseToast(ViewModel.Loc.Format("ToastIndexSyncDoneFormat", count, acc.Email));
        }
        catch (Exception ex)
        {
            ViewModel.RaiseToast(ViewModel.Loc.Format("ToastIndexSyncFailedFormat", ex.Message));
        }
        finally
        {
            ConnectingBanner.Visibility = Visibility.Collapsed;
            btn.IsEnabled = true;
        }
    }

    private async void OnChangeRootFolderClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not GoogleAccountProfile acc) return;

        var input = new TextBox
        {
            Text = acc.RootFolderName,
            PlaceholderText = ViewModel.Loc["AccountsChangeRootPlaceholder"]
        };

        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = ViewModel.Loc["AccountsChangeRootTitle"],
            Content = input,
            PrimaryButtonText = ViewModel.Loc["AccountsChangeRootPrimary"],
            CloseButtonText = ViewModel.Loc.Cancel,
            DefaultButton = ContentDialogButton.Primary
        };
        UiScalingService.Instance.ApplyToDialog(dlg);

        if (await dlg.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(input.Text))
        {
            ConnectingBanner.Visibility = Visibility.Visible;
            try
            {
                string folderName = input.Text.Trim();
                acc.RootFolderName = folderName;

                if (!acc.IsRcloneProvider)
                {
                    var (service, _) = await Task.Run(() => ViewModel.AuthService.CreateDriveClientAsync(acc.AccountId));
                    using (service)
                    {
                        acc.RootFolderId = await GoogleAuthService.EnsureRootFolderAsync(service, folderName);
                    }
                }

                await Task.Run(() => ViewModel.Database.UpsertAccountAsync(acc));
                ConnectingStatusText.Text = ViewModel.Loc.Format("AccountsIndexingFolderFormat", folderName, acc.Email);
                await Task.Run(() => ViewModel.SyncCloudIndexForAccountAsync(acc));
                await ViewModel.ReloadAccountsAsync();
                _ = Task.Run(ViewModel.ScanAllSourcesAndRebuildTimelineAsync);
                ViewModel.RaiseToast(ViewModel.Loc.Format("ToastRootFolderChangedFormat", folderName));
            }
            catch (Exception ex)
            {
                ViewModel.RaiseToast(ViewModel.Loc.Format("ToastRootFolderFailedFormat", ex.Message));
            }
            finally
            {
                ConnectingBanner.Visibility = Visibility.Collapsed;
            }
        }
    }

    private async void OnDisconnectAccountClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is GoogleAccountProfile acc)
        {
            await Task.Run(async () =>
            {
                if (acc.IsRcloneProvider)
                {
                    ViewModel.RcloneService.RemoveRemoteFromConfig(acc.AccountId);
                }
                else
                {
                    ViewModel.AuthService.RemoveAccountTokens(acc.AccountId);
                }
                await ViewModel.Database.RemoveAccountAsync(acc.AccountId);
            });
            await ViewModel.ReloadAccountsAsync();
            _ = Task.Run(ViewModel.ScanAllSourcesAndRebuildTimelineAsync);
            ViewModel.RaiseToast(ViewModel.Loc.Format("ToastAccountDisconnectedFormat", acc.Email));
        }
    }
}
