using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public enum CopyItemSourceKind
{
    LocalCopy,
    CloudDownloadAndCopy,
    AlreadyInDestination
}

public sealed record CopyProgressReport(
    int CurrentIndex,
    int TotalCount,
    string FileName,
    bool IsCloudDownload,
    string StageMessage,
    long ItemBytesProcessed,
    long ItemTotalBytes,
    long BatchBytesProcessed,
    long BatchTotalBytes,
    double SpeedBytesPerSec);

public sealed record CopiedItemOutcome(
    UnifiedFootageItem Item,
    CopyItemSourceKind Kind,
    string FinalFilePath,
    string? FinalSrtPath,
    string? FinalProxyPath,
    string ComputedMd5,
    long BytesTransferred);

public sealed record BatchCopyResult(
    string DestinationFolder,
    IReadOnlyList<CopiedItemOutcome> Outcomes,
    int CopiedLocalCount,
    int DownloadedCloudCount,
    int AlreadyThereCount,
    IReadOnlyList<(string FileName, string ErrorMessage)> Errors)
{
    public int SucceededCount => CopiedLocalCount + DownloadedCloudCount + AlreadyThereCount;
    public int FailedCount => Errors.Count;
}

public delegate Task<string> CloudFileDownloadDelegate(
    UnifiedFootageItem item,
    GoogleAccountProfile account,
    string tempDestinationPath,
    Action<(long BytesTransferred, long TotalBytes, double SpeedBytesPerSec)> onProgress,
    CancellationToken ct);

public delegate Task<string?> CloudCompanionSrtFetchDelegate(
    UnifiedFootageItem item,
    GoogleAccountProfile account,
    CancellationToken ct);
