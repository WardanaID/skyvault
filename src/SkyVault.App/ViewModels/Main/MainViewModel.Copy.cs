using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using SkyVault.Core.Localization;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.App.ViewModels;

public sealed partial class MainViewModel
{
    private CancellationTokenSource? _copyCts;
    private string? _lastCopiedHighlightFilePath;

    // Floating Bottom-Right "Salin ke" (Local Copy / Cloud Download + Copy) Progress Card state
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CopyWidgetVisibility))]
    private bool _isCopyWidgetVisible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CopyCancelVisibility))]
    [NotifyPropertyChangedFor(nameof(CopyDismissVisibility))]
    [NotifyPropertyChangedFor(nameof(CopyOpenFolderVisibility))]
    private bool _isCopyRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CopyOpenFolderVisibility))]
    private string _lastCopyDestinationFolder = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CopyOpenFolderVisibility))]
    private bool _canOpenCopyDestination;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CopyBatchProgressVisibility))]
    private bool _hasMultipleCopyItems;

    public Visibility CopyWidgetVisibility => IsCopyWidgetVisible ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CopyCancelVisibility => IsCopyRunning ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CopyDismissVisibility => !IsCopyRunning ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CopyOpenFolderVisibility =>
        (!IsCopyRunning && CanOpenCopyDestination && !string.IsNullOrWhiteSpace(LastCopyDestinationFolder))
            ? Visibility.Visible
            : Visibility.Collapsed;
    public Visibility CopyBatchProgressVisibility => HasMultipleCopyItems ? Visibility.Visible : Visibility.Collapsed;

    [ObservableProperty]
    private string _copyWidgetHeaderText = LocalizationService.Instance["CopyWidgetDefaultHeader"];

    [ObservableProperty]
    private string _copySpeedText = "--";

    [ObservableProperty]
    private string _currentCopyingFileName = "--";

    [ObservableProperty]
    private string _currentCopyingPercentText = "0%";

    [ObservableProperty]
    private string _currentCopyingStageText = LocalizationService.Instance["CopyWidgetPreparing"];

    [ObservableProperty]
    private string _currentCopyingBytesText = "0 B / 0 B";

    [ObservableProperty]
    private string _currentCopyingDestText = string.Empty;

    [ObservableProperty]
    private double _currentCopyingFileProgress;

    [ObservableProperty]
    private bool _isCurrentCopyIndeterminate;

    [ObservableProperty]
    private double _overallCopyProgress;

    [ObservableProperty]
    private string _overallCopySummary = string.Empty;

    [RelayCommand]
    public void CancelCopyOperation()
    {
        try { _copyCts?.Cancel(); } catch { }
    }

    [RelayCommand]
    public void DismissCopyWidget()
    {
        if (!IsCopyRunning)
        {
            IsCopyWidgetVisible = false;
        }
    }

    [RelayCommand]
    public void OpenCopyDestinationFolder()
    {
        if (string.IsNullOrWhiteSpace(LastCopyDestinationFolder))
        {
            return;
        }

        Helpers.NativeFileDialogs.OpenFolderInExplorerOffThread(LastCopyDestinationFolder, _lastCopiedHighlightFilePath);
    }

    public async Task CopySelectedToFolderAsync(string destinationFolder)
    {
        if (string.IsNullOrWhiteSpace(destinationFolder)) return;

        if (IsCopyRunning)
        {
            IsCopyWidgetVisible = true;
            RaiseToast(Loc["ToastCopyAlreadyRunning"]);
            return;
        }

        var selectedItems = _masterCatalog.Where(i => i.IsSelected).ToList();
        if (selectedItems.Count == 0) return;

        bool anyCloudOnly = selectedItems.Any(i =>
            (string.IsNullOrWhiteSpace(i.LocalFilePath) || !File.Exists(i.LocalFilePath)) &&
            (string.IsNullOrWhiteSpace(i.StagingFilePath) || !File.Exists(i.StagingFilePath)) &&
            !string.IsNullOrWhiteSpace(i.CloudFileId));

        if (anyCloudOnly && Accounts.Count == 0)
        {
            RaiseToast(Loc["ToastCopyConnectDriveFirst"]);
            bool allCloudOnly = selectedItems.All(i =>
                (string.IsNullOrWhiteSpace(i.LocalFilePath) || !File.Exists(i.LocalFilePath)) &&
                (string.IsNullOrWhiteSpace(i.StagingFilePath) || !File.Exists(i.StagingFilePath)));
            if (allCloudOnly)
            {
                App.MainAppWindow?.NavigateByTag("accounts");
                return;
            }
        }

        string destFull = Path.GetFullPath(destinationFolder);
        var accountsSnapshot = Accounts.ToList();
        var activeAccSnapshot = ActiveTargetAccount;

        var cts = new CancellationTokenSource();
        var prevCopyCts = Interlocked.Exchange(ref _copyCts, cts);
        prevCopyCts?.Cancel();
        prevCopyCts?.Dispose();

        long totalBatchBytes = selectedItems.Sum(i => Math.Max(0L, i.SizeBytes));
        var firstItem = selectedItems[0];

        ClearSelection();

        IsCopyRunning = true;
        IsCopyWidgetVisible = true;
        CanOpenCopyDestination = false;
        _lastCopiedHighlightFilePath = null;
        LastCopyDestinationFolder = destFull;
        HasMultipleCopyItems = selectedItems.Count > 1;
        CopyWidgetHeaderText = anyCloudOnly
            ? Loc.Format("CopyHeaderDownloadAndCopyFormat", 1, selectedItems.Count)
            : Loc.Format("CopyHeaderCopyingFormat", 1, selectedItems.Count);
        CopySpeedText = Loc["CopySpeedPreparing"];
        CurrentCopyingFileName = firstItem.FileName;
        CurrentCopyingPercentText = "0%";
        CurrentCopyingStageText = anyCloudOnly
            ? Loc["CopyStageConnectingDrive"]
            : Loc["CopyStagePreparingLocal"];
        CurrentCopyingBytesText = $"0 B / {UnifiedFootageItem.FormatBytes(firstItem.SizeBytes)}";
        CurrentCopyingDestText = Loc.Format("CopyDestFormat", destFull);
        CurrentCopyingFileProgress = 0;
        IsCurrentCopyIndeterminate = true;
        OverallCopyProgress = 0;
        OverallCopySummary = Loc.FormatFileCountAndBytes(selectedItems.Count, totalBatchBytes, UnifiedFootageItem.FormatBytes(totalBatchBytes));

        object progressLock = new();
        CopyProgressReport latestReport = default!;
        bool uiQueued = false;
        long lastDispatchTick = 0;
        int lastIndex = -1;
        string lastStage = string.Empty;

        Action<CopyProgressReport> handleReport = rep =>
        {
            bool schedule = false;
            lock (progressLock)
            {
                latestReport = rep;
                long now = Environment.TickCount64;
                bool urgent = rep.CurrentIndex != lastIndex ||
                              !string.Equals(rep.StageMessage, lastStage, StringComparison.Ordinal) ||
                              (rep.ItemTotalBytes > 0 && rep.ItemBytesProcessed >= rep.ItemTotalBytes);
                if (!uiQueued && (urgent || now - lastDispatchTick >= 120))
                {
                    uiQueued = true;
                    schedule = true;
                }
            }

            if (!schedule) return;

            RunOnUi(() =>
            {
                CopyProgressReport snap;
                lock (progressLock)
                {
                    snap = latestReport;
                    uiQueued = false;
                    lastDispatchTick = Environment.TickCount64;
                    lastIndex = snap.CurrentIndex;
                    lastStage = snap.StageMessage;
                }

                if (!IsCopyRunning) return;

                double itemPct = snap.ItemTotalBytes > 0
                    ? Math.Clamp((snap.ItemBytesProcessed * 100.0) / snap.ItemTotalBytes, 0.0, 100.0)
                    : 0.0;

                double batchPct = snap.BatchTotalBytes > 0
                    ? Math.Clamp((snap.BatchBytesProcessed * 100.0) / snap.BatchTotalBytes, 0.0, 100.0)
                    : itemPct;

                CopyWidgetHeaderText = snap.IsCloudDownload
                    ? Loc.Format("CopyHeaderDownloadAndCopyFormat", snap.CurrentIndex, snap.TotalCount)
                    : Loc.Format("CopyHeaderCopyingFormat", snap.CurrentIndex, snap.TotalCount);
                CurrentCopyingFileName = snap.FileName;
                CurrentCopyingStageText = snap.StageMessage;
                IsCurrentCopyIndeterminate = snap.IsCloudDownload && snap.ItemBytesProcessed == 0;
                CurrentCopyingFileProgress = IsCurrentCopyIndeterminate ? 0 : itemPct;
                CurrentCopyingPercentText = $"{itemPct:0.0}%";
                CurrentCopyingBytesText = $"{UnifiedFootageItem.FormatBytes(snap.ItemBytesProcessed)} / {UnifiedFootageItem.FormatBytes(snap.ItemTotalBytes)}";
                CopySpeedText = snap.SpeedBytesPerSec > 1.0
                    ? $"{UnifiedFootageItem.FormatBytes((long)snap.SpeedBytesPerSec)}/s"
                    : (snap.IsCloudDownload ? Loc["CopySpeedDownloading"] : Loc["CopySpeedCopying"]);
                OverallCopyProgress = batchPct;
                OverallCopySummary = $"{UnifiedFootageItem.FormatBytes(snap.BatchBytesProcessed)} / {UnifiedFootageItem.FormatBytes(snap.BatchTotalBytes)} ({batchPct:0.0}%)";
            });
        };

        try
        {
            var batchProgress = new InlineProgress<CopyProgressReport>(handleReport);

            var result = await Task.Run(() => CopyService.ExecuteCopyBatchAsync(
                selectedItems,
                destFull,
                item => accountsSnapshot.FirstOrDefault(a => a.AccountId == item.CloudAccountId)
                        ?? accountsSnapshot.FirstOrDefault(a => string.Equals(a.Email, item.CloudAccountEmail, StringComparison.OrdinalIgnoreCase))
                        ?? activeAccSnapshot
                        ?? accountsSnapshot.FirstOrDefault(),
                batchProgress,
                cancellationToken: cts.Token), cts.Token).ConfigureAwait(false);

            bool touchedIndexedSource = await CacheCopiedHashesAndCheckIfIndexedAsync(result).ConfigureAwait(false);
            if (touchedIndexedSource)
            {
                await ScanAllSourcesAndRebuildTimelineAsync().ConfigureAwait(false);
            }

            bool destExists = Directory.Exists(destFull);
            string? singleHighlightFile = result.Outcomes.Count == 1 && File.Exists(result.Outcomes[0].FinalFilePath)
                ? result.Outcomes[0].FinalFilePath
                : null;

            RunOnUi(() =>
            {
                _lastCopiedHighlightFilePath = singleHighlightFile;
                CanOpenCopyDestination = destExists;
                IsCopyRunning = false;
                IsCurrentCopyIndeterminate = false;
                CurrentCopyingFileProgress = 100;
                CurrentCopyingPercentText = "100%";
                OverallCopyProgress = 100;
                CopySpeedText = result.FailedCount == 0 ? Loc["StatusDone"] : Loc.Format("CopyIssuesCountFormat", result.FailedCount);

                string summaryMsg = BuildCopyResultToast(result);
                CopyWidgetHeaderText = result.FailedCount == 0
                    ? Loc.Format("CopyDoneHeaderFormat", result.SucceededCount)
                    : Loc.Format("CopyPartialHeaderFormat", result.SucceededCount, result.FailedCount);
                CurrentCopyingStageText = result.FailedCount == 0
                    ? Loc["CopyDoneStage"]
                    : result.Errors[0].ErrorMessage;
                OverallCopySummary = summaryMsg;
                RaiseToast(summaryMsg);
            });
        }
        catch (OperationCanceledException)
        {
            bool cancelDirExists = Directory.Exists(destFull);
            RunOnUi(() =>
            {
                CanOpenCopyDestination = cancelDirExists;
                IsCopyRunning = false;
                IsCurrentCopyIndeterminate = false;
                CopySpeedText = Loc["StatusCancelled"];
                CopyWidgetHeaderText = Loc["CopyCancelledHeader"];
                CurrentCopyingStageText = Loc["CopyCancelledStage"];
                RaiseToast(Loc["ToastCopyCancelled"]);
            });
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.LogError("CopyTo", ex.Message, null, $"Dest={destFull}", ex);
            bool errDirExists = Directory.Exists(destFull);
            RunOnUi(() =>
            {
                CanOpenCopyDestination = errDirExists;
                IsCopyRunning = false;
                IsCurrentCopyIndeterminate = false;
                CopySpeedText = Loc["StatusFailed"];
                CopyWidgetHeaderText = Loc["CopyFailedHeader"];
                CurrentCopyingStageText = ex.Message;
                RaiseToast(Loc.Format("ToastCopyFailedFormat", ex.Message));
            });
        }
    }

    private async Task<bool> CacheCopiedHashesAndCheckIfIndexedAsync(BatchCopyResult result)
    {
        if (result.Outcomes.Count == 0) return false;

        var watched = await Database.GetWatchedFoldersAsync().ConfigureAwait(false);
        var removableRoots = Scanner.GetDetectedRemovableDrives().Select(d => d.DriveRoot).ToList();
        bool anyInIndexedSource = false;

        foreach (var outcome in result.Outcomes)
        {
            if (!File.Exists(outcome.FinalFilePath)) continue;

            if (removableRoots.Any(r => !string.IsNullOrWhiteSpace(r) &&
                                        outcome.FinalFilePath.StartsWith(r, StringComparison.OrdinalIgnoreCase)))
            {
                anyInIndexedSource = true;
            }

            var matchedFolder = watched.FirstOrDefault(wf =>
                outcome.FinalFilePath.StartsWith(wf.FolderPath, StringComparison.OrdinalIgnoreCase));

            if (matchedFolder is not null)
            {
                anyInIndexedSource = true;
                if (!string.IsNullOrWhiteSpace(outcome.ComputedMd5))
                {
                    var fi = new FileInfo(outcome.FinalFilePath);
                    long lastWriteTicks = 0;
                    try { lastWriteTicks = fi.LastWriteTimeUtc.Ticks; } catch { }
                    string rel = Path.GetRelativePath(Path.GetFullPath(matchedFolder.FolderPath), fi.FullName)
                        .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
                    await Database.UpsertCachedMd5Async(
                        matchedFolder.FolderPath,
                        rel,
                        fi.Length,
                        lastWriteTicks,
                        outcome.ComputedMd5).ConfigureAwait(false);
                }
            }
        }

        return anyInIndexedSource;
    }

    private string BuildCopyResultToast(BatchCopyResult result)
    {
        var parts = new List<string>(3);
        if (result.CopiedLocalCount > 0)
        {
            parts.Add(Loc.Format("CopyPartLocalFormat", result.CopiedLocalCount));
        }
        if (result.DownloadedCloudCount > 0)
        {
            parts.Add(Loc.Format("CopyPartCloudFormat", result.DownloadedCloudCount));
        }
        if (result.AlreadyThereCount > 0)
        {
            parts.Add(Loc.Format("CopyPartAlreadyFormat", result.AlreadyThereCount));
        }

        string core = parts.Count > 0
            ? string.Join(", ", parts)
            : Loc["CopyNone"];

        if (result.FailedCount > 0)
        {
            return Loc.Format("CopyResultWithErrorsFormat", core, result.FailedCount, result.Errors[0].ErrorMessage);
        }

        return Loc.Format("CopyResultSuccessFormat", core, result.DestinationFolder);
    }
}
