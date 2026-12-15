using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using SkyVault.App.ViewModels;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.App.Views;

public sealed partial class SettingsPage : Page
{
    public MainViewModel ViewModel => App.ViewModel;
    private bool _loading = true;
    private bool _checkingUpdates;
    private bool _showFullChangelog;
    private IReadOnlyList<AppReleaseChangelogEntry> _changelogEntries = [];

    public SettingsPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            ViewModel.PropertyChanged += OnViewModelPropertyChanged;

            _loading = true;
            LanguageCombo.SelectedIndex = ViewModel.Settings.LanguageCode.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            SyncComboLabelsAndSelection();
            SyncScalingControlsFromViewModel();
            SyncProxyCheck.IsChecked = ViewModel.Settings.SyncProxyFiles;
            MinimizeTrayCheck.IsChecked = ViewModel.Settings.MinimizeToTray;
            VerifyLiveCheck.IsChecked = true;
            AutoCheckUpdatesBox.IsChecked = ViewModel.Settings.AutoCheckUpdates;
            CheckUpdateNowBtnText.Text = _checkingUpdates
                ? ViewModel.Loc["SettingsCheckingUpdateBtn"]
                : ViewModel.Loc.SettingsCheckUpdateBtn;
            _loading = false;

            // Populate cached/embedded changelog immediately, then refresh in background
            _changelogEntries = ViewModel.UpdateService.GetCachedOrEmbeddedChangelogs();
            RenderSettingsChangelog();
            _ = LoadChangelogsInBackgroundAsync(forceRefresh: false);
        };

        Unloaded += (_, _) =>
        {
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        };
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.UiScalePercent) or nameof(MainViewModel.TextScalePercent))
        {
            ViewModel.RunOnUi(() =>
            {
                _loading = true;
                SyncScalingControlsFromViewModel();
                _loading = false;
            });
        }
    }

    private void SyncScalingControlsFromViewModel()
    {
        int uiIdx = UiScalePercentToComboIndex(ViewModel.UiScalePercent);
        UiScaleDefaultItem.Content = ViewModel.Loc.SettingsScaleDefaultLabel;
        if (UiScaleCombo.SelectedIndex != uiIdx)
        {
            UiScaleCombo.SelectedIndex = -1;
            UiScaleCombo.SelectedIndex = uiIdx;
        }

        if (Math.Abs(TextScaleSlider.Value - ViewModel.TextScalePercent) > 0.1)
        {
            TextScaleSlider.Value = ViewModel.TextScalePercent;
        }
    }

    private static int UiScalePercentToComboIndex(int percent)
    {
        int norm = UiScalingPolicy.NormalizeUiScalePercent(percent);
        for (int i = 0; i < UiScalingPolicy.UiScalePresets.Count; i++)
        {
            if (UiScalingPolicy.UiScalePresets[i] == norm)
            {
                return i;
            }
        }
        return 1; // 100%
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
        UiScaleDefaultItem.Content = ViewModel.Loc.SettingsScaleDefaultLabel;

        // Force WinUI 3 ComboBox closed-face ContentPresenter to re-latch updated ComboBoxItem.Content immediately
        ThemeCombo.SelectedIndex = -1;
        ThemeCombo.SelectedIndex = themeIdx;

        CloudQualityCombo.SelectedIndex = -1;
        CloudQualityCombo.SelectedIndex = qualityIdx;

        int uiIdx = UiScalePercentToComboIndex(ViewModel.UiScalePercent);
        UiScaleCombo.SelectedIndex = -1;
        UiScaleCombo.SelectedIndex = uiIdx;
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
        RenderSettingsChangelog();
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

    private async void OnUiScaleComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || UiScaleCombo.SelectedItem is not ComboBoxItem cbi || cbi.Tag is not string rawTag) return;
        if (int.TryParse(rawTag, out int percent))
        {
            await ViewModel.SetUiScalePercentAsync(percent, showToast: false);
        }
    }

    private async void OnDecreaseUiScaleClicked(object sender, RoutedEventArgs e)
    {
        await ViewModel.StepUiScaleAsync(-1, showToast: false);
    }

    private async void OnIncreaseUiScaleClicked(object sender, RoutedEventArgs e)
    {
        await ViewModel.StepUiScaleAsync(+1, showToast: false);
    }

    private async void OnTextScaleSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_loading) return;
        int targetPercent = (int)Math.Round(e.NewValue);
        await ViewModel.SetTextScalePercentAsync(targetPercent);
    }

    private async void OnDecreaseTextScaleClicked(object sender, RoutedEventArgs e)
    {
        await ViewModel.StepTextScaleAsync(-1);
    }

    private async void OnIncreaseTextScaleClicked(object sender, RoutedEventArgs e)
    {
        await ViewModel.StepTextScaleAsync(+1);
    }

    private async void OnResetScalingClicked(object sender, RoutedEventArgs e)
    {
        await ViewModel.ResetDisplayScalingAsync(showToast: true);
    }

    private async void OnToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        ViewModel.Settings.SyncProxyFiles = SyncProxyCheck.IsChecked == true;
        ViewModel.Settings.MinimizeToTray = MinimizeTrayCheck.IsChecked == true;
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

    private async Task LoadChangelogsInBackgroundAsync(bool forceRefresh)
    {
        ChangelogLoadingRing.IsActive = true;
        ChangelogLoadingRing.Visibility = Visibility.Visible;
        RefreshChangelogBtn.IsEnabled = false;
        try
        {
            var entries = await ViewModel.LoadReleaseChangelogsAsync(forceRefresh);
            DispatcherQueue.TryEnqueue(() =>
            {
                _changelogEntries = entries;
                RenderSettingsChangelog();
                if (forceRefresh)
                {
                    ViewModel.RaiseToast(ViewModel.Loc["SettingsChangelogRefreshedToast"]);
                }
            });
        }
        finally
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                ChangelogLoadingRing.IsActive = false;
                ChangelogLoadingRing.Visibility = Visibility.Collapsed;
                RefreshChangelogBtn.IsEnabled = true;
            });
        }
    }

    private void RenderSettingsChangelog()
    {
        var loc = ViewModel.Loc;
        var primaryStyle = Application.Current.Resources.TryGetValue("VaultPrimaryButtonStyle", out object? pObj) ? pObj as Style : null;
        var subtleStyle = Application.Current.Resources.TryGetValue("VaultSubtleButtonStyle", out object? sObj) ? sObj as Style : null;

        LatestChangelogTabBtn.Style = _showFullChangelog ? subtleStyle : primaryStyle;
        FullChangelogTabBtn.Style = _showFullChangelog ? primaryStyle : subtleStyle;

        if (_changelogEntries.Count == 0)
        {
            ChangelogSummarySubtext.Text = loc["SettingsChangelogLoading"];
            SettingsChangelogMarkdown.Markdown = loc["UpdateDlgDefaultNotes"];
            return;
        }

        if (_showFullChangelog)
        {
            ChangelogSummarySubtext.Text = loc.Format("SettingsChangelogFullHeaderFormat", _changelogEntries.Count);
            SettingsChangelogMarkdown.Markdown = AppUpdateService.BuildFullChangelogMarkdown(_changelogEntries);
        }
        else
        {
            var latest = _changelogEntries[0];
            string datePart = latest.PublishedAtUtc.HasValue
                ? $"  •  {latest.PublishedAtUtc.Value.ToLocalTime().ToString("dd MMM yyyy", loc.CurrentCulture)}"
                : string.Empty;
            ChangelogSummarySubtext.Text = loc.Format("SettingsChangelogLatestHeaderFormat", latest.Version, datePart);
            SettingsChangelogMarkdown.Markdown = string.IsNullOrWhiteSpace(latest.BodyMarkdown)
                ? loc["UpdateDlgDefaultNotes"]
                : latest.BodyMarkdown.Trim();
        }

        ChangelogScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
    }

    private void OnLatestChangelogTabClicked(object sender, RoutedEventArgs e)
    {
        if (!_showFullChangelog) return;
        _showFullChangelog = false;
        RenderSettingsChangelog();
    }

    private void OnFullChangelogTabClicked(object sender, RoutedEventArgs e)
    {
        if (_showFullChangelog) return;
        _showFullChangelog = true;
        RenderSettingsChangelog();
    }

    private async void OnRefreshChangelogClicked(object sender, RoutedEventArgs e)
    {
        await LoadChangelogsInBackgroundAsync(forceRefresh: true);
    }

    private async void OnOpenFullChangelogDialogClicked(object sender, RoutedEventArgs e)
    {
        if (App.MainAppWindow is not null)
        {
            await App.MainAppWindow.ShowChangelogDialogAsync();
        }
    }
}
