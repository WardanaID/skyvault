using System.Collections.Concurrent;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.App.ViewModels;

public sealed partial class MainViewModel
{
    private readonly SemaphoreSlim _labelSaveLock = new(1, 1);
    private readonly SemaphoreSlim _cloudLabelSyncLock = new(1, 1);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _cloudLabelPushDebounce = new(StringComparer.Ordinal);
    private List<TagSummaryItem> _persistedTagSummaries = [];
    private bool _suppressFavoritesRebuild;

    [ObservableProperty]
    private FavoritesFilterMode _favoritesFilter = FavoritesFilterMode.AllLabeled;

    [ObservableProperty]
    private MediaFilterMode _favoritesMediaFilter = MediaFilterMode.AllMedia;

    [ObservableProperty]
    private string? _selectedTagFilter;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAnyLabeledFootage))]
    [NotifyPropertyChangedFor(nameof(FavoritesEmptyLibraryVisibility))]
    [NotifyPropertyChangedFor(nameof(FavoritesEmptyFilteredVisibility))]
    private int _labeledFootageCount;

    [ObservableProperty]
    private int _favoritesOnlyCount;

    [ObservableProperty]
    private int _taggedOnlyCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCatalogTags))]
    private int _distinctTagCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FavoritesListVisibility))]
    [NotifyPropertyChangedFor(nameof(FavoritesEmptyLibraryVisibility))]
    [NotifyPropertyChangedFor(nameof(FavoritesEmptyFilteredVisibility))]
    private bool _isEmptyFavoritesView = true;

    [ObservableProperty]
    private string _favoritesStatsSummaryText = string.Empty;

    public bool HasAnyLabeledFootage => LabeledFootageCount > 0;
    public bool HasCatalogTags => DistinctTagCount > 0;
    public Visibility FavoritesListVisibility => !IsEmptyFavoritesView ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FavoritesEmptyLibraryVisibility => (IsEmptyFavoritesView && LabeledFootageCount == 0) ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FavoritesEmptyFilteredVisibility => (IsEmptyFavoritesView && LabeledFootageCount > 0) ? Visibility.Visible : Visibility.Collapsed;

    public List<UnifiedFootageItem> GetVisibleFavoritesFlatItems()
    {
        return FavoritesGroups.SelectMany(g => g.Items).ToList();
    }

    public List<TagSummaryItem> GetTagSuggestionsForItem(UnifiedFootageItem? item, string? query)
    {
        var combined = new List<TagSummaryItem>(CatalogTags.Count + _persistedTagSummaries.Count);
        combined.AddRange(CatalogTags);
        combined.AddRange(_persistedTagSummaries);
        return FootageLabelEngine.BuildTagSuggestions(query, combined, item?.Tags ?? []);
    }

    public List<string> GetAllKnownTagNames()
    {
        var names = new List<string>(CatalogTags.Count + _persistedTagSummaries.Count);
        foreach (var t in CatalogTags) names.Add(t.Name);
        foreach (var t in _persistedTagSummaries) names.Add(t.Name);
        return names;
    }

    public bool ToggleFavorite(UnifiedFootageItem item)
    {
        if (item is null) return false;
        item.IsFavorite = !item.IsFavorite;
        PersistItemLabelsAndRefreshUi(item);
        return item.IsFavorite;
    }

    public List<string> AddTagsToItem(UnifiedFootageItem item, string rawInput)
    {
        if (item is null || string.IsNullOrWhiteSpace(rawInput)) return [];

        var resolved = FootageLabelEngine.ParseAndResolveTags(rawInput, GetAllKnownTagNames());
        var added = new List<string>();

        foreach (var tag in resolved)
        {
            if (!item.HasTag(tag))
            {
                item.Tags.Add(tag);
                added.Add(tag);
            }
        }

        if (added.Count > 0)
        {
            PersistItemLabelsAndRefreshUi(item);
        }

        return added;
    }

    public bool RemoveTagFromItem(UnifiedFootageItem item, string tagName)
    {
        if (item is null || string.IsNullOrWhiteSpace(tagName)) return false;

        string? existing = item.Tags.FirstOrDefault(t => string.Equals(t, tagName.Trim(), StringComparison.OrdinalIgnoreCase));
        if (existing is null) return false;

        item.Tags.Remove(existing);
        PersistItemLabelsAndRefreshUi(item);
        return true;
    }

    private void PersistItemLabelsAndRefreshUi(UnifiedFootageItem item)
    {
        RebuildFavoritesGroupsOnUi();
        LabelsUpdated?.Invoke(this, EventArgs.Empty);

        var keysSnapshot = FootageLabelEngine.BuildIdentityKeys(item, includeFallbackSignature: true);
        bool isFavSnapshot = item.IsFavorite;
        var tagsSnapshot = item.Tags.ToList();
        DateTime editedUtc = DateTime.UtcNow;
        string? cloudFileId = CloudStreamService.IsRealGoogleDriveFileId(item.CloudFileId)
            ? item.CloudFileId
            : null;
        GoogleAccountProfile? targetAcc = cloudFileId is not null ? ResolveCloudAccountForItem(item) : null;
        string fileName = item.FileName;

        _ = Task.Run(async () =>
        {
            string? savedItemId = null;
            await _labelSaveLock.WaitAsync().ConfigureAwait(false);
            try
            {
                savedItemId = await Database.SaveFootageLabelStateAsync(
                    keysSnapshot,
                    isFavSnapshot,
                    tagsSnapshot,
                    updatedUtc: editedUtc,
                    markPendingCloudSync: true).ConfigureAwait(false);
                var refreshedPersisted = await Database.LoadAllPersistedTagSummariesAsync().ConfigureAwait(false);
                RunOnUi(() => _persistedTagSummaries = refreshedPersisted);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.LogWarning("Labels", $"Gagal menyimpan favorit/tag: {ex.Message}", fileName);
            }
            finally
            {
                _labelSaveLock.Release();
            }

            if (cloudFileId is not null && targetAcc is not null && !string.IsNullOrWhiteSpace(savedItemId))
            {
                ScheduleDebouncedCloudLabelPush(targetAcc, cloudFileId);
            }
        });
    }

    private void ScheduleDebouncedCloudLabelPush(GoogleAccountProfile account, string driveFileId)
    {
        if (!CloudStreamService.IsRealGoogleDriveFileId(driveFileId)) return;

        var cts = new CancellationTokenSource();
        var previous = _cloudLabelPushDebounce.AddOrUpdate(driveFileId, cts, (_, old) =>
        {
            try { old.Cancel(); } catch { }
            try { old.Dispose(); } catch { }
            return cts;
        });
        _ = previous;
        var token = cts.Token;
        string accountId = account.AccountId;
        bool isRclone = account.IsRcloneProvider;

        _ = Task.Run(async () =>
        {
            try
            {
                // Coalesce rapid consecutive tag/favorite clicks on the same clip into one clean Drive PATCH
                await Task.Delay(350, token).ConfigureAwait(false);

                var pendingForAccount = await Database.GetPendingCloudLabelPushesAsync(accountId).ConfigureAwait(false);
                var targetPush = pendingForAccount.FirstOrDefault(p =>
                    string.Equals(p.DriveFileId, driveFileId, StringComparison.Ordinal));
                if (targetPush is null || token.IsCancellationRequested)
                {
                    return;
                }

                var (ok, writtenChunks) = isRclone
                    ? await RcloneService.UpdateFileLabelPropertiesAsync(
                        accountId,
                        targetPush.DriveFileId,
                        targetPush.IsFavorite,
                        targetPush.Tags,
                        targetPush.UpdatedUtc,
                        targetPush.PreviousCloudTagChunks,
                        targetPush.FileName,
                        token).ConfigureAwait(false)
                    : await DriveSyncService.UpdateFileLabelPropertiesAsync(
                        accountId,
                        targetPush.DriveFileId,
                        targetPush.IsFavorite,
                        targetPush.Tags,
                        targetPush.UpdatedUtc,
                        targetPush.PreviousCloudTagChunks,
                        targetPush.FileName,
                        token).ConfigureAwait(false);

                if (ok)
                {
                    await Database.MarkFootageLabelCloudSyncedAsync(
                        targetPush.ItemId,
                        targetPush.UpdatedUtc,
                        writtenChunks).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.LogWarning("Labels", $"Sinkronisasi cloud favorit/tag tertunda: {ex.Message}", driveFileId);
            }
            finally
            {
                if (_cloudLabelPushDebounce.TryGetValue(driveFileId, out var active) && ReferenceEquals(active, cts))
                {
                    _cloudLabelPushDebounce.TryRemove(driveFileId, out _);
                }
                cts.Dispose();
            }
        }, CancellationToken.None);
    }

    public async Task SyncAllAccountsCloudLabelsInBackgroundAsync(CancellationToken ct = default)
    {
        if (!await _cloudLabelSyncLock.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            var accountsSnapshot = await Database.GetAccountsAsync().ConfigureAwait(false);
            if (accountsSnapshot.Count == 0) return;

            bool anyLocalChange = false;
            foreach (var acc in accountsSnapshot)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    bool changed = acc.IsRcloneProvider
                        ? await RcloneService.SyncAccountCloudLabelsAsync(acc, ct).ConfigureAwait(false)
                        : await DriveSyncService.SyncAccountCloudLabelsAsync(acc, ct).ConfigureAwait(false);
                    if (changed)
                    {
                        anyLocalChange = true;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    AppDiagnosticsLogger.LogWarning("Labels", $"Gagal sinkron label cloud untuk {acc.Email}: {ex.Message}");
                }
            }

            if (anyLocalChange && !ct.IsCancellationRequested)
            {
                var refreshedLabels = await Database.LoadAllFootageLabelsAsync(includeTombstones: true).ConfigureAwait(false);
                var refreshedPersistedTags = await Database.LoadAllPersistedTagSummariesAsync().ConfigureAwait(false);

                RunOnUi(() =>
                {
                    var newlyLinked = FootageLabelEngine.HydrateCatalogLabels(
                        _masterCatalog,
                        refreshedLabels,
                        resetUnmatchedItems: true);
                    _persistedTagSummaries = refreshedPersistedTags;
                    RebuildFavoritesGroupsOnUi();
                    LabelsUpdated?.Invoke(this, EventArgs.Empty);

                    if (newlyLinked.Count > 0)
                    {
                        _ = Task.Run(() => Database.LinkFootageLabelKeysBatchAsync(newlyLinked));
                    }
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _cloudLabelSyncLock.Release();
        }
    }

    public void RebuildFavoritesGroupsOnUi()
    {
        LabeledFootageCount = _masterCatalog.Count(i => i.HasFavoriteOrTags);
        FavoritesOnlyCount = _masterCatalog.Count(i => i.IsFavorite);
        TaggedOnlyCount = _masterCatalog.Count(i => i.HasTags);

        var tagSummaries = FootageLabelEngine.BuildCatalogTagSummaries(_masterCatalog);
        CatalogTags.Clear();
        foreach (var tag in tagSummaries)
        {
            CatalogTags.Add(tag);
        }
        DistinctTagCount = CatalogTags.Count;

        if (!string.IsNullOrWhiteSpace(SelectedTagFilter) &&
            !CatalogTags.Any(t => string.Equals(t.Name, SelectedTagFilter, StringComparison.OrdinalIgnoreCase)))
        {
            _suppressFavoritesRebuild = true;
            try
            {
                SelectedTagFilter = null;
            }
            finally
            {
                _suppressFavoritesRebuild = false;
            }
        }

        var labeledItems = FootageLabelEngine.FilterLabeledCatalog(
            _masterCatalog,
            FavoritesFilter,
            SelectedTagFilter);

        var groups = ComparisonEngine.BuildTimelineGroups(
            labeledItems,
            TimelineFilterMode.All,
            FavoritesMediaFilter,
            accountIdFilter: null,
            searchQuery: SearchQuery,
            languageCode: Loc.LanguageCode);

        FavoritesGroups.Clear();
        foreach (var g in groups)
        {
            g.CardWidth = CardWidth;
            g.CardHeight = TimelineCardHeight;
            FavoritesGroups.Add(g);
        }

        IsEmptyFavoritesView = FavoritesGroups.Count == 0;
        FavoritesStatsSummaryText = Loc.Format(
            "FavoritesStatsFormat",
            LabeledFootageCount,
            FavoritesOnlyCount,
            DistinctTagCount);
    }

    public void ResetFavoritesFilters()
    {
        _suppressFavoritesRebuild = true;
        try
        {
            FavoritesFilter = FavoritesFilterMode.AllLabeled;
            FavoritesMediaFilter = MediaFilterMode.AllMedia;
            SelectedTagFilter = null;
        }
        finally
        {
            _suppressFavoritesRebuild = false;
        }

        if (!string.IsNullOrWhiteSpace(SearchQuery))
        {
            SearchQuery = string.Empty;
        }
        else
        {
            RebuildFavoritesGroupsOnUi();
        }
    }

    partial void OnFavoritesFilterChanged(FavoritesFilterMode value)
    {
        if (!_suppressFavoritesRebuild) RebuildFavoritesGroupsOnUi();
    }

    partial void OnFavoritesMediaFilterChanged(MediaFilterMode value)
    {
        if (!_suppressFavoritesRebuild) RebuildFavoritesGroupsOnUi();
    }

    partial void OnSelectedTagFilterChanged(string? value)
    {
        if (!_suppressFavoritesRebuild) RebuildFavoritesGroupsOnUi();
    }
}
