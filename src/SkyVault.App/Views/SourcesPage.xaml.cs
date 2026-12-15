using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SkyVault.App.Helpers;
using SkyVault.App.Services;
using SkyVault.App.ViewModels;
using SkyVault.App.Views.Dialogs;
using WinRT.Interop;

namespace SkyVault.App.Views;

public sealed partial class SourcesPage : Page
{
    public MainViewModel ViewModel => App.ViewModel;
    private bool _initializing = true;

    public SourcesPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _initializing = true;
            StagingPathText.Text = ViewModel.Settings.StagingFolderPath;
            AutoCleanStagingCheck.IsChecked = ViewModel.Settings.AutoCleanStaging;
            _initializing = false;
        };
    }

    private async void OnSyncDriveClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string driveRoot)
        {
            await ViewModel.EnqueueAllPendingOnDriveAsync(driveRoot, quickOffload: false);
        }
    }

    private async void OnQuickOffloadDriveClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string driveRoot)
        {
            await ViewModel.EnqueueAllPendingOnDriveAsync(driveRoot, quickOffload: true);
        }
    }

    private async void OnFreeUpDriveClicked(object sender, RoutedEventArgs e)
    {
        string? driveRoot = (sender as Button)?.Tag as string;
        var plan = ViewModel.CreateFreeUpSpacePlan(driveRoot);
        var dialog = new FreeUpSpaceDialog(ViewModel, plan) { XamlRoot = XamlRoot };
        UiScalingService.Instance.ApplyToDialog(dialog);
        await dialog.ShowAsync();
    }

    private async void OnChangeStagingFolderClicked(object sender, RoutedEventArgs e)
    {
        var folder = PickFolderInstant(ViewModel.Loc["PickStagingFolderTitle"]);
        if (string.IsNullOrWhiteSpace(folder)) return;

        ViewModel.Settings.StagingFolderPath = folder;
        StagingPathText.Text = folder;
        await Task.Run(() => ViewModel.Database.SaveSettingsAsync(ViewModel.Settings));
    }

    private async void OnAutoCleanChanged(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        ViewModel.Settings.AutoCleanStaging = AutoCleanStagingCheck.IsChecked == true;
        await Task.Run(() => ViewModel.Database.SaveSettingsAsync(ViewModel.Settings));
    }

    private async void OnAddWatchedFolderClicked(object sender, RoutedEventArgs e)
    {
        var folder = PickFolderInstant(ViewModel.Loc["PickLocalFootageFolderTitle"]);
        if (string.IsNullOrWhiteSpace(folder)) return;

        await Task.Run(() => ViewModel.Database.AddWatchedFolderAsync(folder));
        _ = Task.Run(ViewModel.ScanAllSourcesAndRebuildTimelineAsync);
    }

    private async void OnRemoveWatchedFolderClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string folderPath)
        {
            await Task.Run(() => ViewModel.Database.RemoveWatchedFolderAsync(folderPath));
            _ = Task.Run(ViewModel.ScanAllSourcesAndRebuildTimelineAsync);
        }
    }

    private static string? PickFolderInstant(string title)
    {
        if (App.MainAppWindow is null) return null;
        IntPtr hwnd = WindowNative.GetWindowHandle(App.MainAppWindow);
        return NativeFileDialogs.PickFolder(hwnd, title);
    }
}
