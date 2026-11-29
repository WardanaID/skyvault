using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SkyVault.App.ViewModels;
using SkyVault.Core.Models;

namespace SkyVault.App.Views;

public sealed partial class SettingsPage : Page
{
    public MainViewModel ViewModel => App.ViewModel;
    private bool _loading = true;

    public SettingsPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _loading = true;
            LanguageCombo.SelectedIndex = ViewModel.Settings.LanguageCode.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            ThemeCombo.SelectedIndex = ViewModel.Settings.ThemeMode switch
            {
                "Light" => 1,
                "System" => 2,
                _ => 0
            };
            CloudQualityCombo.SelectedIndex = ViewModel.Settings.CloudStreamQuality switch
            {
                CloudStreamQuality.DataSaver => 1,
                CloudStreamQuality.StandardBuffered => 2,
                CloudStreamQuality.Original => 3,
                _ => 0
            };
            SyncProxyCheck.IsChecked = ViewModel.Settings.SyncProxyFiles;
            MinimizeTrayCheck.IsChecked = ViewModel.Settings.MinimizeToTray;
            VerifyLiveCheck.IsChecked = ViewModel.Settings.VerifyLiveBeforeDelete;
            AutoCheckUpdatesBox.IsChecked = ViewModel.Settings.AutoCheckUpdates;
            _loading = false;
        };
    }

    private async void OnLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || LanguageCombo.SelectedItem is not ComboBoxItem cbi || cbi.Tag is not string code) return;
        ViewModel.Settings.LanguageCode = code;
        ViewModel.Loc.LanguageCode = code;
        ViewModel.RebuildFilteredGroupsOnUi();
        await ViewModel.Database.SaveSettingsAsync(ViewModel.Settings);
    }

    private async void OnThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ThemeCombo.SelectedItem is not ComboBoxItem cbi || cbi.Tag is not string mode) return;
        ViewModel.Settings.ThemeMode = mode;
        App.MainAppWindow?.ApplyThemeSetting(mode);
        await ViewModel.Database.SaveSettingsAsync(ViewModel.Settings);
    }

    private async void OnCloudQualityChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || CloudQualityCombo.SelectedItem is not ComboBoxItem cbi || cbi.Tag is not string tag) return;
        if (Enum.TryParse<CloudStreamQuality>(tag, ignoreCase: true, out var q))
        {
            ViewModel.Settings.CloudStreamQuality = q;
            await ViewModel.Database.SaveSettingsAsync(ViewModel.Settings);
        }
    }

    private async void OnToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        ViewModel.Settings.SyncProxyFiles = SyncProxyCheck.IsChecked == true;
        ViewModel.Settings.MinimizeToTray = MinimizeTrayCheck.IsChecked == true;
        ViewModel.Settings.VerifyLiveBeforeDelete = VerifyLiveCheck.IsChecked == true;
        ViewModel.Settings.AutoCheckUpdates = AutoCheckUpdatesBox.IsChecked == true;
        await ViewModel.Database.SaveSettingsAsync(ViewModel.Settings);
    }

    private async void OnCheckUpdateNowClicked(object sender, RoutedEventArgs e)
    {
        CheckUpdateNowBtn.IsEnabled = false;
        CheckUpdateNowBtnText.Text = "Memeriksa...";
        try
        {
            await ViewModel.CheckForAppUpdatesAsync(isManualUserCheck: true);
        }
        finally
        {
            CheckUpdateNowBtn.IsEnabled = true;
            CheckUpdateNowBtnText.Text = "Periksa Pembaruan";
        }
    }

    private void OnCopyErrorLogsClicked(object sender, RoutedEventArgs e)
    {
        ViewModel.CopyAllDiagnosticsToClipboard(errorsAndRetriesOnly: true);
    }

    private async void OnOpenDiagnosticsDialogClicked(object sender, RoutedEventArgs e)
    {
        if (App.MainAppWindow is not null)
        {
            await App.MainAppWindow.ShowDiagnosticsLogDialogAsync();
        }
    }
}
