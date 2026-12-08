using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SkyVault.App.ViewModels;
using SkyVault.Core.Models;

namespace SkyVault.App.Views;

public sealed partial class SettingsPage : Page
{
    public MainViewModel ViewModel => App.ViewModel;
    private bool _loading = true;
    private bool _checkingUpdates;

    public SettingsPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _loading = true;
            LanguageCombo.SelectedIndex = ViewModel.Settings.LanguageCode.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            SyncComboLabelsAndSelection();
            SyncProxyCheck.IsChecked = ViewModel.Settings.SyncProxyFiles;
            MinimizeTrayCheck.IsChecked = ViewModel.Settings.MinimizeToTray;
            VerifyLiveCheck.IsChecked = ViewModel.Settings.VerifyLiveBeforeDelete;
            AutoCheckUpdatesBox.IsChecked = ViewModel.Settings.AutoCheckUpdates;
            CheckUpdateNowBtnText.Text = _checkingUpdates
                ? ViewModel.Loc["SettingsCheckingUpdateBtn"]
                : ViewModel.Loc.SettingsCheckUpdateBtn;
            _loading = false;
        };
    }

    private void SyncComboLabelsAndSelection()
    {
        int themeIdx = ViewModel.Settings.ThemeMode switch
        {
            "Light" => 1,
            "System" => 2,
            _ => 0
        };

        int qualityIdx = ViewModel.Settings.CloudStreamQuality switch
        {
            CloudStreamQuality.DataSaver => 1,
            CloudStreamQuality.StandardBuffered => 2,
            CloudStreamQuality.Original => 3,
            _ => 0
        };

        ThemeDarkItem.Content = ViewModel.Loc.ThemeDark;
        ThemeLightItem.Content = ViewModel.Loc.ThemeLight;
        ThemeSystemItem.Content = ViewModel.Loc.ThemeSystem;

        QualityAutoItem.Content = ViewModel.Loc.QualityAuto;
        QualityDataSaverItem.Content = ViewModel.Loc.QualityDataSaver;
        QualityStandardItem.Content = ViewModel.Loc.QualityStandard;
        QualityOriginalItem.Content = ViewModel.Loc.QualityOriginal;

        // Force WinUI 3 ComboBox closed-face ContentPresenter to re-latch updated ComboBoxItem.Content immediately
        ThemeCombo.SelectedIndex = -1;
        ThemeCombo.SelectedIndex = themeIdx;

        CloudQualityCombo.SelectedIndex = -1;
        CloudQualityCombo.SelectedIndex = qualityIdx;
    }

    private async void OnLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || LanguageCombo.SelectedItem is not ComboBoxItem cbi || cbi.Tag is not string code) return;
        ViewModel.Settings.LanguageCode = code;
        ViewModel.Loc.LanguageCode = code;

        _loading = true;
        SyncComboLabelsAndSelection();
        CheckUpdateNowBtnText.Text = _checkingUpdates
            ? ViewModel.Loc["SettingsCheckingUpdateBtn"]
            : ViewModel.Loc.SettingsCheckUpdateBtn;
        _loading = false;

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
        _checkingUpdates = true;
        CheckUpdateNowBtn.IsEnabled = false;
        CheckUpdateNowBtnText.Text = ViewModel.Loc["SettingsCheckingUpdateBtn"];
        try
        {
            await ViewModel.CheckForAppUpdatesAsync(isManualUserCheck: true);
        }
        finally
        {
            _checkingUpdates = false;
            CheckUpdateNowBtn.IsEnabled = true;
            CheckUpdateNowBtnText.Text = ViewModel.Loc.SettingsCheckUpdateBtn;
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
