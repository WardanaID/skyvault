using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using SkyVault.Core.Models;

namespace SkyVault.App.ViewModels;

public sealed partial class MainViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveAccountQuotaBarVisibility))]
    [NotifyPropertyChangedFor(nameof(ActiveAccountCompactInitials))]
    [NotifyPropertyChangedFor(nameof(ActiveAccountPillText))]
    [NotifyPropertyChangedFor(nameof(ActiveAccountDisplayEmail))]
    [NotifyPropertyChangedFor(nameof(ActiveAccountQuotaDisplay))]
    [NotifyPropertyChangedFor(nameof(ActiveAccountTooltipText))]
    private GoogleAccountProfile? _activeTargetAccount;

    private System.ComponentModel.PropertyChangedEventHandler? _activeAccountPropHandler;

    public Visibility ActiveAccountQuotaBarVisibility =>
        ActiveTargetAccount is { HasQuotaLimit: true } ? Visibility.Visible : Visibility.Collapsed;

    public string ActiveAccountCompactInitials =>
        ActiveTargetAccount?.Initials ?? "G";

    public string ActiveAccountPillText =>
        ActiveTargetAccount is { Email.Length: > 0 } acc ? acc.Email : Loc["NoDriveAccountShort"];

    public string ActiveAccountDisplayEmail =>
        ActiveTargetAccount is { Email.Length: > 0 } acc ? acc.Email : Loc["ConnectGoogleDrive"];

    public string ActiveAccountQuotaDisplay =>
        ActiveTargetAccount is { } acc ? acc.FormattedQuotaSummary : Loc.Format("QuotaUsedOnly", "0 B");

    public string ActiveAccountTooltipText =>
        ActiveTargetAccount is { } acc
            ? $"{Loc.ActiveUploadTarget}: {acc.Email}\n{acc.FormattedQuotaSummary}\n{Loc["StagingBuffer"]}: {StagingSummaryText}"
            : $"{Loc.ActiveUploadTarget}: {Loc["ConnectGoogleDrive"]}\n{Loc["StagingBuffer"]}: {StagingSummaryText}";

    partial void OnActiveTargetAccountChanged(GoogleAccountProfile? oldValue, GoogleAccountProfile? newValue)
    {
        if (oldValue is not null && _activeAccountPropHandler is not null)
        {
            oldValue.PropertyChanged -= _activeAccountPropHandler;
        }

        if (newValue is not null)
        {
            _activeAccountPropHandler ??= (_, _) =>
            {
                OnPropertyChanged(nameof(ActiveAccountQuotaBarVisibility));
                OnPropertyChanged(nameof(ActiveAccountCompactInitials));
                OnPropertyChanged(nameof(ActiveAccountPillText));
                OnPropertyChanged(nameof(ActiveAccountDisplayEmail));
                OnPropertyChanged(nameof(ActiveAccountQuotaDisplay));
                OnPropertyChanged(nameof(ActiveAccountTooltipText));
            };
            newValue.PropertyChanged += _activeAccountPropHandler;
        }
    }

    private async Task HealAccountsMetadataInBackgroundAsync(List<GoogleAccountProfile>? initialSnapshots = null)
    {
        var snapshots = initialSnapshots ?? await Database.GetAccountsAsync().ConfigureAwait(false);
        bool anyUpdated = false;
        foreach (var snap in snapshots)
        {
            if (snap.IsRcloneProvider)
            {
                var (updated, _, _, _, _) = await RcloneService.TryHealAccountProfileAsync(snap).ConfigureAwait(false);
                if (updated) anyUpdated = true;
            }
            else
            {
                bool updated = await AuthService.TryRefreshAccountProfileAsync(snap).ConfigureAwait(false);
                if (updated) anyUpdated = true;
            }
        }

        if (anyUpdated)
        {
            await ReloadAccountsAsync().ConfigureAwait(false);
        }
    }

    public async Task ReloadAccountsAsync()
    {
        var list = await Task.Run(() => Database.GetAccountsAsync()).ConfigureAwait(false);
        RunOnUi(() =>
        {
            Accounts.Clear();
            foreach (var acc in list) Accounts.Add(acc);
            ActiveTargetAccount = Accounts.FirstOrDefault(a => a.IsActiveUploadTarget) ?? Accounts.FirstOrDefault();
        });
    }

    public GoogleAccountProfile? ResolveCloudAccountForItem(UnifiedFootageItem item)
    {
        return Accounts.FirstOrDefault(a => a.AccountId == item.CloudAccountId)
               ?? Accounts.FirstOrDefault(a => string.Equals(a.Email, item.CloudAccountEmail, StringComparison.OrdinalIgnoreCase))
               ?? ActiveTargetAccount
               ?? Accounts.FirstOrDefault();
    }

    public async Task<int> SyncCloudIndexForAccountAsync(
        GoogleAccountProfile account,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        CloudIndexSyncResult res = account.IsRcloneProvider
            ? await RcloneService.SyncAccountCloudIndexAsync(account, progress, ct).ConfigureAwait(false)
            : await DriveSyncService.SyncAccountCloudIndexAsync(account, progress, ct).ConfigureAwait(false);

        RunOnUi(() =>
        {
            if (!string.IsNullOrWhiteSpace(res.ResolvedEmail)) account.Email = res.ResolvedEmail;
            if (!string.IsNullOrWhiteSpace(res.ResolvedDisplayName)) account.DisplayName = res.ResolvedDisplayName;
            if (res.QuotaUsedBytes >= 0) account.QuotaUsedBytes = res.QuotaUsedBytes;
            if (res.QuotaTotalBytes >= 0) account.QuotaTotalBytes = res.QuotaTotalBytes;
            if (!string.IsNullOrWhiteSpace(res.RootFolderId)) account.RootFolderId = res.RootFolderId;
            account.IndexedClipCount = res.IndexedClipCount;
            account.LastSyncedUtc = res.SyncedUtc;
            OnPropertyChanged(nameof(ActiveTargetAccount));
            OnPropertyChanged(nameof(ActiveAccountQuotaBarVisibility));
            OnPropertyChanged(nameof(ActiveAccountPillText));
            OnPropertyChanged(nameof(ActiveAccountDisplayEmail));
            OnPropertyChanged(nameof(ActiveAccountQuotaDisplay));
            OnPropertyChanged(nameof(ActiveAccountTooltipText));
        });

        return res.IndexedClipCount;
    }

    public async Task<bool> VerifyCloudFileLiveDualProviderAsync(
        string accountId,
        string driveFileId,
        long expectedSize,
        string expectedMd5,
        CancellationToken ct = default)
    {
        var acc = Accounts.FirstOrDefault(a => a.AccountId == accountId);
        if (acc is not null && acc.IsRcloneProvider)
        {
            var matchedItem = _masterCatalog.FirstOrDefault(i => i.CloudFileId == driveFileId);
            return await RcloneService.VerifyCloudFileLiveViaRcloneAsync(
                acc,
                driveFileId,
                matchedItem?.CloudFolderPath ?? acc.RootFolderName,
                matchedItem?.FileName ?? string.Empty,
                expectedSize,
                expectedMd5,
                ct).ConfigureAwait(false);
        }

        return await DriveSyncService.VerifyFileLiveOnDriveAsync(accountId, driveFileId, expectedSize, expectedMd5, ct).ConfigureAwait(false);
    }
}
