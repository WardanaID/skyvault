using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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
        ConnectingBanner.Visibility = Visibility.Visible;
        ConnectingStatusText.Text = "Membuka browser... Pilih akun Google kamu dan klik Izinkan (Allow).";

        try
        {
            // Returns in <0.3s right after browser redirect!
            var account = await Task.Run(() => ViewModel.RcloneService.ConnectAccountOneClickAsync());
            await ViewModel.ReloadAccountsAsync();

            // Immediately dismiss login spinner so UI feels instant!
            ConnectingBanner.Visibility = Visibility.Collapsed;
            OneClickConnectBtn.IsEnabled = true;
            ViewModel.RaiseToast($"Akun {account.Email} berhasil terhubung! Mengindeks isi Google Drive di latar belakang...");

            // Run initial cloud index asynchronously without blocking UI
            _ = Task.Run(async () =>
            {
                try
                {
                    int indexedCount = await ViewModel.SyncCloudIndexForAccountAsync(account).ConfigureAwait(false);
                    await ViewModel.ReloadAccountsAsync().ConfigureAwait(false);
                    await ViewModel.ScanAllSourcesAndRebuildTimelineAsync().ConfigureAwait(false);
                    ViewModel.RaiseToast($"Indeks {account.Email} siap ({indexedCount} file terdata).");
                }
                catch (Exception syncEx)
                {
                    ViewModel.RaiseToast($"Indeks awal {account.Email} tertunda: {syncEx.Message}");
                }
            });
        }
        catch (Exception ex)
        {
            ConnectingBanner.Visibility = Visibility.Collapsed;
            OneClickConnectBtn.IsEnabled = true;
            ViewModel.RaiseToast($"Login 1-Klik dibatalkan atau gagal: {ex.Message}");
        }
    }

    private async void OnOpenOAuthWizardClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new OAuthSetupWizardDialog(ViewModel) { XamlRoot = XamlRoot };
        await dialog.ShowAsync();
    }

    private async void OnSetActiveAccountClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is GoogleAccountProfile acc)
        {
            await Task.Run(() => ViewModel.Database.SetActiveAccountAsync(acc.AccountId));
            await ViewModel.ReloadAccountsAsync();
            ViewModel.RaiseToast($"{acc.Email} ditetapkan sebagai target upload aktif.");
        }
    }

    private async void OnSyncAccountIndexClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not GoogleAccountProfile acc) return;

        btn.IsEnabled = false;
        ConnectingBanner.Visibility = Visibility.Visible;
        ConnectingStatusText.Text = $"Menyinkronkan indeks MD5 dari {acc.Email}...";

        try
        {
            var progress = new Progress<string>(msg => ConnectingStatusText.Text = msg);
            int count = await Task.Run(() => ViewModel.SyncCloudIndexForAccountAsync(acc, progress));
            await ViewModel.ReloadAccountsAsync();
            _ = Task.Run(ViewModel.ScanAllSourcesAndRebuildTimelineAsync);
            ViewModel.RaiseToast($"Sinkronisasi selesai: {count} file terindeks dari {acc.Email}.");
        }
        catch (Exception ex)
        {
            ViewModel.RaiseToast($"Sinkronisasi indeks gagal: {ex.Message}");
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
            PlaceholderText = "Misal: SkyVault Drone Footage"
        };

        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Ubah Folder Utama Drone di Google Drive",
            Content = input,
            PrimaryButtonText = "Simpan & Sinkronkan",
            CloseButtonText = "Batal",
            DefaultButton = ContentDialogButton.Primary
        };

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
                ConnectingStatusText.Text = $"Mengindeks /{folderName} pada {acc.Email}...";
                await Task.Run(() => ViewModel.SyncCloudIndexForAccountAsync(acc));
                await ViewModel.ReloadAccountsAsync();
                _ = Task.Run(ViewModel.ScanAllSourcesAndRebuildTimelineAsync);
                ViewModel.RaiseToast($"Folder utama diubah ke /{folderName}.");
            }
            catch (Exception ex)
            {
                ViewModel.RaiseToast($"Gagal mengatur folder utama: {ex.Message}");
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
                await ViewModel.Database.RemoveAccountAsync(acc.AccountId);
            });
            await ViewModel.ReloadAccountsAsync();
            _ = Task.Run(ViewModel.ScanAllSourcesAndRebuildTimelineAsync);
            ViewModel.RaiseToast($"Akun {acc.Email} dilepaskan dari SkyVault.");
        }
    }
}
