using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SkyVault.App.Helpers;
using SkyVault.App.Services;
using SkyVault.App.ViewModels;
using SkyVault.Core.Models;
using Windows.System;
using WinRT.Interop;

namespace SkyVault.App.Views;

public sealed partial class DriveExplorerPage : Page
{
    public MainViewModel ViewModel => App.ViewModel;

    private GoogleAccountProfile? _selectedAccount;
    private string _currentRelPath = string.Empty;
    private readonly Stack<(string RelPath, string FolderId)> _folderHistory = new();
    private string _currentFolderId = "root";
    private List<DriveExplorerItem> _allCurrentItems = [];
    private readonly ObservableCollection<DriveExplorerItem> _filteredItems = [];
    private bool _suppressAccountEvent;

    public DriveExplorerPage()
    {
        InitializeComponent();
        FilesListView.ItemsSource = _filteredItems;
        Loaded += OnPageLoaded;
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        _suppressAccountEvent = true;
        ExplorerAccountCombo.Items.Clear();

        if (ViewModel.Accounts.Count == 0)
        {
            NoAccountPanel.Visibility = Visibility.Visible;
            FilesListView.Visibility = Visibility.Collapsed;
            _suppressAccountEvent = false;
            return;
        }

        NoAccountPanel.Visibility = Visibility.Collapsed;
        FilesListView.Visibility = Visibility.Visible;

        int activeIdx = 0;
        for (int i = 0; i < ViewModel.Accounts.Count; i++)
        {
            var acc = ViewModel.Accounts[i];
            ExplorerAccountCombo.Items.Add(new ComboBoxItem
            {
                Content = $"{acc.Email} ({acc.FormattedQuotaSummary})",
                Tag = acc
            });
            if (acc.IsActiveUploadTarget) activeIdx = i;
        }

        ExplorerAccountCombo.SelectedIndex = activeIdx;
        _selectedAccount = ViewModel.Accounts[activeIdx];
        _suppressAccountEvent = false;

        // Default open into Drone Root Folder for immediate convenience
        await NavigateToFolderAsync(_selectedAccount.RootFolderName, _selectedAccount.IsRcloneProvider ? "" : _selectedAccount.RootFolderId, clearStack: true);
    }

    private async void OnAccountComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressAccountEvent) return;
        if (ExplorerAccountCombo.SelectedItem is ComboBoxItem cbi && cbi.Tag is GoogleAccountProfile acc)
        {
            _selectedAccount = acc;
            await NavigateToFolderAsync(acc.RootFolderName, acc.IsRcloneProvider ? "" : acc.RootFolderId, clearStack: true);
        }
    }

    private async Task NavigateToFolderAsync(string targetRelPath, string targetFolderId, bool clearStack = false)
    {
        if (_selectedAccount is null) return;

        if (clearStack)
        {
            _folderHistory.Clear();
        }

        _currentRelPath = targetRelPath.Trim('/');
        _currentFolderId = string.IsNullOrWhiteSpace(targetFolderId) ? "root" : targetFolderId;
        CurrentPathText.Text = string.IsNullOrEmpty(_currentRelPath) ? "My Drive /" : $"My Drive / {_currentRelPath}";
        UpFolderBtn.IsEnabled = !string.IsNullOrEmpty(_currentRelPath);

        await ReloadCurrentDirectoryAsync();
    }

    private async Task ReloadCurrentDirectoryAsync()
    {
        if (_selectedAccount is null) return;

        SetBusy(true, ViewModel.Loc.Format("ExplorerLoadingFolderFormat", string.IsNullOrEmpty(_currentRelPath) ? "" : _currentRelPath));
        try
        {
            var acc = _selectedAccount;
            string path = _currentRelPath;
            string fid = _currentFolderId;

            var entries = await Task.Run(() =>
                acc.IsRcloneProvider
                    ? ViewModel.RcloneService.ListDirectoryAsync(acc, path)
                    : ViewModel.DriveSyncService.ListDirectoryByFolderIdAsync(acc.AccountId, fid, path));

            _allCurrentItems = entries;
            ApplyFilter();
        }
        catch (Exception ex)
        {
            ViewModel.RaiseToast(ViewModel.Loc.Format("ExplorerLoadErrorFormat", ex.Message));
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void ApplyFilter()
    {
        string term = LocalFilterBox.Text?.Trim() ?? string.Empty;
        var filtered = string.IsNullOrEmpty(term)
            ? _allCurrentItems
            : _allCurrentItems.Where(i => i.Name.Contains(term, StringComparison.OrdinalIgnoreCase)).ToList();

        _filteredItems.Clear();
        foreach (var item in filtered) _filteredItems.Add(item);

        EmptyFolderText.Visibility = (_selectedAccount is not null && _filteredItems.Count == 0)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void OnFilterTextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void OnListSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        bool hasSel = FilesListView.SelectedItem is DriveExplorerItem;
        DownloadBtn.IsEnabled = hasSel;
        RenameBtn.IsEnabled = hasSel;
        DeleteBtn.IsEnabled = hasSel;
        OpenWebBtn.IsEnabled = FilesListView.SelectedItem is DriveExplorerItem d && !string.IsNullOrWhiteSpace(d.WebViewLink);
    }

    private async void OnListDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (FilesListView.SelectedItem is DriveExplorerItem item && item.IsDirectory)
        {
            _folderHistory.Push((_currentRelPath, _currentFolderId));
            await NavigateToFolderAsync(item.RelativePath, item.Id);
        }
    }

    private async void OnUpFolderClicked(object sender, RoutedEventArgs e)
    {
        if (_folderHistory.Count > 0)
        {
            var prev = _folderHistory.Pop();
            await NavigateToFolderAsync(prev.RelPath, prev.FolderId);
            return;
        }

        if (!string.IsNullOrEmpty(_currentRelPath))
        {
            int slashIdx = _currentRelPath.LastIndexOf('/');
            string parentRel = slashIdx > 0 ? _currentRelPath[..slashIdx] : string.Empty;
            await NavigateToFolderAsync(parentRel, "root");
        }
    }

    private async void OnGoMyDriveRootClicked(object sender, RoutedEventArgs e)
    {
        await NavigateToFolderAsync(string.Empty, "root", clearStack: true);
    }

    private async void OnGoDroneRootClicked(object sender, RoutedEventArgs e)
    {
        if (_selectedAccount is null) return;
        await NavigateToFolderAsync(_selectedAccount.RootFolderName, _selectedAccount.IsRcloneProvider ? "" : _selectedAccount.RootFolderId, clearStack: true);
    }

    private async void OnRefreshClicked(object sender, RoutedEventArgs e) => await ReloadCurrentDirectoryAsync();

    private async void OnNewFolderClicked(object sender, RoutedEventArgs e)
    {
        if (_selectedAccount is null) return;

        var box = new TextBox { PlaceholderText = ViewModel.Loc["ExplorerNewFolderPlaceholder"] };
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = ViewModel.Loc["ExplorerNewFolderTitle"],
            Content = box,
            PrimaryButtonText = ViewModel.Loc["ExplorerNewFolderPrimary"],
            CloseButtonText = ViewModel.Loc.Cancel,
            DefaultButton = ContentDialogButton.Primary
        };
        UiScalingService.Instance.ApplyToDialog(dlg);

        if (await dlg.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(box.Text))
        {
            string name = box.Text.Trim();
            SetBusy(true, ViewModel.Loc.Format("ExplorerCreatingFolderFormat", name));
            try
            {
                var acc = _selectedAccount;
                await Task.Run(() => acc.IsRcloneProvider
                    ? ViewModel.RcloneService.CreateFolderAsync(acc, _currentRelPath, name)
                    : ViewModel.DriveSyncService.CreateFolderByIdAsync(acc.AccountId, _currentFolderId, name));
                await ReloadCurrentDirectoryAsync();
            }
            catch (Exception ex)
            {
                ViewModel.RaiseToast(ex.Message);
            }
            finally
            {
                SetBusy(false);
            }
        }
    }

    private async void OnUploadFileHereClicked(object sender, RoutedEventArgs e)
    {
        if (_selectedAccount is null || App.MainAppWindow is null) return;

        IntPtr hwnd = WindowNative.GetWindowHandle(App.MainAppWindow);
        string? localFile = NativeFileDialogs.PickAnyFile(hwnd, ViewModel.Loc["ExplorerPickUploadFileTitle"]);
        if (string.IsNullOrWhiteSpace(localFile) || !File.Exists(localFile)) return;

        var acc = _selectedAccount;
        string targetFolder = _currentRelPath;
        string fileName = Path.GetFileName(localFile);
        long totalBytes = new FileInfo(localFile).Length;

        SetBusy(true, ViewModel.Loc.Format("ExplorerUploadingInitFormat", fileName));
        try
        {
            var progress = new Progress<(long Bytes, double Speed)>(p =>
            {
                double pct = totalBytes > 0 ? (p.Bytes * 100.0) / totalBytes : 0;
                string spd = p.Speed > 1 ? $" @ {UnifiedFootageItem.FormatBytes((long)p.Speed)}/s" : "";
                ExplorerBusyText.Text = ViewModel.Loc.Format(
                    "ExplorerUploadingProgressFormat",
                    fileName,
                    pct,
                    UnifiedFootageItem.FormatBytes(p.Bytes),
                    UnifiedFootageItem.FormatBytes(totalBytes),
                    spd);
            });

            if (acc.IsRcloneProvider)
            {
                await Task.Run(() => ViewModel.RcloneService.UploadLocalFileToDriveFolderAsync(acc, localFile, targetFolder, progress));
            }
            else
            {
                var input = new UploadExecutionInput(
                    Guid.NewGuid().ToString("N"),
                    fileName,
                    localFile,
                    null,
                    null,
                    false,
                    totalBytes,
                    string.Empty,
                    acc.AccountId,
                    acc.Email,
                    acc.RootFolderId,
                    acc.RootFolderName,
                    acc.AuthProvider,
                    string.Empty,
                    SkyVault.Core.Services.DroneMediaScanner.ExtractCaptureTimeLocal(new FileInfo(localFile)),
                    null);
                await Task.Run(() => ViewModel.DriveSyncService.UploadJobResumableAsync(
                    input,
                    () => 0,
                    snap => ((IProgress<(long, double)>)progress).Report((snap.BytesSent, snap.SpeedBytesPerSec))));
            }

            await ReloadCurrentDirectoryAsync();
            _ = Task.Run(async () =>
            {
                await ViewModel.SyncCloudIndexForAccountAsync(acc).ConfigureAwait(false);
                ViewModel.RunOnUi(RefreshAccountComboLabels);
                await ViewModel.ScanAllSourcesAndRebuildTimelineAsync().ConfigureAwait(false);
            });
            ViewModel.RaiseToast(ViewModel.Loc.Format("ExplorerUploadDoneToastFormat", fileName, targetFolder));
        }
        catch (Exception ex)
        {
            ViewModel.RaiseToast(ViewModel.Loc.Format("ExplorerUploadFailToastFormat", ex.Message));
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnDownloadSelectedClicked(object sender, RoutedEventArgs e)
    {
        if (_selectedAccount is null || FilesListView.SelectedItem is not DriveExplorerItem item || App.MainAppWindow is null) return;

        IntPtr hwnd = WindowNative.GetWindowHandle(App.MainAppWindow);
        string? destFolder = NativeFileDialogs.PickFolder(hwnd, ViewModel.Loc.Format("ExplorerPickDownloadFolderFormat", item.Name));
        if (string.IsNullOrWhiteSpace(destFolder)) return;

        var acc = _selectedAccount;
        SetBusy(true, ViewModel.Loc.Format("ExplorerDownloadingInitFormat", item.Name));
        try
        {
            var progress = new Progress<(long Bytes, double Speed)>(p =>
            {
                string spd = p.Speed > 1 ? $" @ {UnifiedFootageItem.FormatBytes((long)p.Speed)}/s" : "";
                ExplorerBusyText.Text = ViewModel.Loc.Format(
                    "ExplorerDownloadingProgressFormat",
                    item.Name,
                    UnifiedFootageItem.FormatBytes(p.Bytes),
                    spd);
            });

            await Task.Run(() => acc.IsRcloneProvider
                ? ViewModel.RcloneService.DownloadEntryToLocalFolderAsync(acc, item, destFolder, progress)
                : ViewModel.DriveSyncService.DownloadFileByIdAsync(acc.AccountId, item.Id, Path.Combine(destFolder, item.Name)));

            ViewModel.RaiseToast(ViewModel.Loc.Format("ExplorerDownloadDoneToastFormat", item.Name, destFolder));
        }
        catch (Exception ex)
        {
            ViewModel.RaiseToast(ViewModel.Loc.Format("ExplorerDownloadFailToastFormat", ex.Message));
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnRenameSelectedClicked(object sender, RoutedEventArgs e)
    {
        if (_selectedAccount is null || FilesListView.SelectedItem is not DriveExplorerItem item) return;

        var box = new TextBox { Text = item.Name };
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = ViewModel.Loc["ExplorerRenameTitle"],
            Content = box,
            PrimaryButtonText = ViewModel.Loc["ExplorerRenamePrimary"],
            CloseButtonText = ViewModel.Loc.Cancel,
            DefaultButton = ContentDialogButton.Primary
        };
        UiScalingService.Instance.ApplyToDialog(dlg);

        if (await dlg.ShowAsync() == ContentDialogResult.Primary &&
            !string.IsNullOrWhiteSpace(box.Text) &&
            !string.Equals(box.Text.Trim(), item.Name, StringComparison.Ordinal))
        {
            string newName = box.Text.Trim();
            SetBusy(true, ViewModel.Loc.Format("ExplorerRenamingFormat", newName));
            try
            {
                var acc = _selectedAccount;
                await Task.Run(() => acc.IsRcloneProvider
                    ? ViewModel.RcloneService.RenameEntryAsync(acc, item, newName)
                    : ViewModel.DriveSyncService.RenameEntryByIdAsync(acc.AccountId, item.Id, newName));
                await ReloadCurrentDirectoryAsync();
            }
            catch (Exception ex)
            {
                ViewModel.RaiseToast(ex.Message);
            }
            finally
            {
                SetBusy(false);
            }
        }
    }

    private async void OnDeleteSelectedClicked(object sender, RoutedEventArgs e)
    {
        if (_selectedAccount is null || FilesListView.SelectedItem is not DriveExplorerItem item) return;

        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = ViewModel.Loc["ExplorerDeleteTitle"],
            Content = ViewModel.Loc.Format("ExplorerDeleteBodyFormat", item.Name, _selectedAccount.Email),
            PrimaryButtonText = ViewModel.Loc["ExplorerDeletePrimary"],
            CloseButtonText = ViewModel.Loc.Cancel,
            DefaultButton = ContentDialogButton.Close
        };
        UiScalingService.Instance.ApplyToDialog(dlg);

        if (await dlg.ShowAsync() == ContentDialogResult.Primary)
        {
            var acc = _selectedAccount;
            SetBusy(true, ViewModel.Loc.Format("ExplorerDeletingFormat", item.Name));
            try
            {
                await Task.Run(() => acc.IsRcloneProvider
                    ? ViewModel.RcloneService.DeleteEntryAsync(acc, item)
                    : ViewModel.DriveSyncService.TrashEntryByIdAsync(acc.AccountId, item.Id));

                await ReloadCurrentDirectoryAsync();

                // Refresh local MD5 cloud index in background so Timeline stays strictly accurate!
                _ = Task.Run(async () =>
                {
                    await ViewModel.SyncCloudIndexForAccountAsync(acc).ConfigureAwait(false);
                    await ViewModel.ScanAllSourcesAndRebuildTimelineAsync().ConfigureAwait(false);
                });
                ViewModel.RaiseToast(ViewModel.Loc.Format("ExplorerDeletedToastFormat", item.Name));
            }
            catch (Exception ex)
            {
                ViewModel.RaiseToast(ex.Message);
            }
            finally
            {
                SetBusy(false);
            }
        }
    }

    private void OnOpenWebClicked(object sender, RoutedEventArgs e)
    {
        if (FilesListView.SelectedItem is DriveExplorerItem item && !string.IsNullOrWhiteSpace(item.WebViewLink))
        {
            NativeFileDialogs.OpenUrlOffThread(item.WebViewLink);
        }
    }

    private void OnGoAccountsClicked(object sender, RoutedEventArgs e) => App.MainAppWindow?.NavigateByTag("accounts");

    private void SetBusy(bool busy, string message = "")
    {
        ExplorerBusyBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ExplorerBusyText.Text = message;
    }

    private void RefreshAccountComboLabels()
    {
        foreach (var item in ExplorerAccountCombo.Items)
        {
            if (item is ComboBoxItem cbi && cbi.Tag is GoogleAccountProfile acc)
            {
                cbi.Content = $"{acc.Email} ({acc.FormattedQuotaSummary})";
            }
        }
    }
}
