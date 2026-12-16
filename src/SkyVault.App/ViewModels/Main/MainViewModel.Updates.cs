using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using SkyVault.Core.Localization;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.App.ViewModels;

public sealed partial class MainViewModel
{
    // Seamless In-App Auto-Update state
    public string CurrentAppVersionDisplay => $"SkyVault v{AppUpdateService.GetCurrentVersionString()} (Windows x64)";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UpdateAvailableVisibility))]
    private bool _isUpdateAvailable;

    public Visibility UpdateAvailableVisibility => IsUpdateAvailable ? Visibility.Visible : Visibility.Collapsed;

    [ObservableProperty]
    private string _updatePillText = LocalizationService.Instance["UpdateAvailablePill"];

    public AppUpdateCheckResult? LatestUpdateInfo { get; private set; }

    // Bottom-right Post-Update Changelog Card state (positioned in BottomRightHudStack like upload card)
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PostUpdateChangelogVisibility))]
    private bool _isPostUpdateChangelogVisible;

    public Visibility PostUpdateChangelogVisibility =>
        IsPostUpdateChangelogVisible ? Visibility.Visible : Visibility.Collapsed;

    [ObservableProperty]
    private string _postUpdateChangelogHeaderText = string.Empty;

    [ObservableProperty]
    private string _postUpdateChangelogSubtitleText = string.Empty;

    [ObservableProperty]
    private string _postUpdateVersionBadgeText = string.Empty;

    [ObservableProperty]
    private string _postUpdateChangelogMarkdown = string.Empty;

    private PostUpdateChangelogNotification? _activePostUpdateNotification;
    private IReadOnlyList<AppReleaseChangelogEntry> _releaseChangelogs = [];

    public IReadOnlyList<AppReleaseChangelogEntry> ReleaseChangelogs => _releaseChangelogs;

    private async Task CheckPostUpdateChangelogOnStartupAsync(AppSettingsModel loadedSettings)
    {
        try
        {
            string currentVerStr = AppUpdateService.GetCurrentVersionString();
            string previousSeenVer = loadedSettings.LastSeenAppVersion;

            var postUpdate = await UpdateService.TryResolvePostUpdateNotificationAsync(
                previousSeenVer,
                Program.LaunchedFromPostUpdate).ConfigureAwait(false);

            if (!string.Equals(previousSeenVer, currentVerStr, StringComparison.OrdinalIgnoreCase))
            {
                loadedSettings.LastSeenAppVersion = currentVerStr;
                await Database.SaveSettingsAsync(loadedSettings).ConfigureAwait(false);
            }

            if (postUpdate is not null)
            {
                await Task.Delay(650).ConfigureAwait(false);
                RunOnUi(() => ShowPostUpdateChangelogCard(postUpdate));
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.LogWarning("AutoUpdate", $"Gagal mengecek changelog pasca-pembaruan: {ex.Message}");
        }
    }

    public async Task<AppUpdateCheckResult> CheckForAppUpdatesAsync(bool isManualUserCheck)
    {
        var checkResult = await Task.Run(() => UpdateService.CheckForUpdatesAsync()).ConfigureAwait(false);

        RunOnUi(() =>
        {
            if (checkResult.IsUpdateAvailable)
            {
                LatestUpdateInfo = checkResult;
                UpdatePillText = Loc.Format("UpdateVersionPillFormat", checkResult.LatestVersion);
                IsUpdateAvailable = true;

                if (isManualUserCheck)
                {
                    _ = App.MainAppWindow?.ShowAppUpdateDialogAsync(checkResult);
                }
                else
                {
                    RaiseToast(Loc.Format("UpdateAvailableToastFormat", checkResult.LatestVersion));
                }
            }
            else if (isManualUserCheck)
            {
                RaiseToast(checkResult.StatusMessage);
            }
        });

        return checkResult;
    }

    public async Task<IReadOnlyList<AppReleaseChangelogEntry>> LoadReleaseChangelogsAsync(bool forceRefresh = false)
    {
        if (!forceRefresh && _releaseChangelogs.Count == 0)
        {
            _releaseChangelogs = UpdateService.GetCachedOrEmbeddedChangelogs();
        }

        var loaded = await Task.Run(() => UpdateService.FetchReleaseChangelogsAsync(forceRefresh)).ConfigureAwait(false);
        _releaseChangelogs = loaded;
        return loaded;
    }

    public void ShowPostUpdateChangelogCard(PostUpdateChangelogNotification notification)
    {
        _activePostUpdateNotification = notification;
        ApplyPostUpdateCardTexts(notification);
        PostUpdateVersionBadgeText = $"v{notification.CurrentVersion}";
        PostUpdateChangelogMarkdown = string.IsNullOrWhiteSpace(notification.ReleaseNotesMarkdown)
            ? Loc["UpdateDlgDefaultNotes"]
            : notification.ReleaseNotesMarkdown.Trim();
        IsPostUpdateChangelogVisible = true;
    }

    private void ApplyPostUpdateCardTexts(PostUpdateChangelogNotification notification)
    {
        PostUpdateChangelogHeaderText = Loc.Format("PostUpdateCardHeaderFormat", notification.CurrentVersion);
        PostUpdateChangelogSubtitleText = !string.IsNullOrWhiteSpace(notification.PreviousVersion) &&
                                          !string.Equals(notification.PreviousVersion, notification.CurrentVersion, StringComparison.OrdinalIgnoreCase)
            ? Loc.Format("PostUpdateCardSubtitleFormat", notification.PreviousVersion, notification.CurrentVersion)
            : notification.Title;
    }

    [RelayCommand]
    public void DismissPostUpdateChangelogCard()
    {
        IsPostUpdateChangelogVisible = false;
    }
}
