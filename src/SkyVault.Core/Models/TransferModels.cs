using CommunityToolkit.Mvvm.ComponentModel;

namespace SkyVault.Core.Models;

public partial class UploadJobRecord : ObservableObject
{
    public string JobId { get; set; } = Guid.NewGuid().ToString("N");
    public string FileName { get; set; } = string.Empty;
    public string SourcePath { get; set; } = string.Empty;
    public string? CompanionSrtPath { get; set; }
    public string? StagingPath { get; set; }
    public bool UseStaging { get; set; }
    public long SizeBytes { get; set; }
    public string Md5Checksum { get; set; } = string.Empty;
    public string TargetAccountId { get; set; } = string.Empty;
    public string TargetAccountEmail { get; set; } = string.Empty;
    public string SessionLabel { get; set; } = string.Empty;
    public DateTime CaptureTimeLocal { get; set; }
    public string? ResumableSessionUri { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressPercent))]
    [NotifyPropertyChangedFor(nameof(FormattedProgress))]
    [NotifyPropertyChangedFor(nameof(CurrentChunk))]
    private long _bytesSent;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFailed))]
    private FootageSyncStatus _status = FootageSyncStatus.Queued;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FormattedSpeed))]
    private double _speedBytesPerSec;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasErrorMessage))]
    private string? _errorMessage;

    [ObservableProperty]
    private string? _fullErrorDetails;

    [ObservableProperty]
    private string _stageText = string.Empty;

    [ObservableProperty]
    private string _etaLabel = string.Empty;

    public bool IsFailed => Status == FootageSyncStatus.Error;
    public bool HasErrorMessage => !string.IsNullOrWhiteSpace(ErrorMessage);
    public double ProgressPercent => SizeBytes > 0 ? Math.Clamp((BytesSent * 100.0) / SizeBytes, 0.0, 100.0) : 0.0;
    public int CurrentChunk => (int)(BytesSent / (64L * 1024 * 1024)) + (BytesSent > 0 ? 1 : 0);
    public int TotalChunks => Math.Max(1, (int)Math.Ceiling(SizeBytes / (64.0 * 1024 * 1024)));
    public bool HasSrt => !string.IsNullOrWhiteSpace(CompanionSrtPath);

    public string FormattedProgress =>
        $"{ProgressPercent:0.0}% ({UnifiedFootageItem.FormatBytes(BytesSent)} / {UnifiedFootageItem.FormatBytes(SizeBytes)})";

    public string FormattedSpeed => SpeedBytesPerSec > 0.1
        ? $"{UnifiedFootageItem.FormatBytes((long)SpeedBytesPerSec)}/s"
        : "--";
}

public enum TransferStage
{
    Preparing,
    HashingLocalMd5,
    StagingToPc,
    ConnectingDrive,
    UploadingStream,
    UploadingCompanionSrt,
    VerifyingServerMd5,
    Completed
}

public readonly record struct TransferProgressSnapshot(
    TransferStage Stage,
    long BytesSent,
    long TotalBytes,
    double SpeedBytesPerSec,
    double? EtaSeconds,
    double ElapsedSeconds,
    int CurrentChunk,
    int TotalChunks,
    string DetailMessage = "");

public readonly record struct CloudIndexSyncResult(
    int IndexedClipCount,
    long QuotaUsedBytes,
    long QuotaTotalBytes,
    string RootFolderId,
    string ResolvedEmail,
    string ResolvedDisplayName,
    DateTime SyncedUtc);

public sealed record UploadExecutionInput(
    string JobId,
    string FileName,
    string SourcePath,
    string? CompanionSrtPath,
    string? StagingPath,
    bool UseStaging,
    long SizeBytes,
    string Md5Checksum,
    string TargetAccountId,
    string TargetAccountEmail,
    string TargetRootFolderId,
    string TargetRootFolderName,
    string AuthProvider,
    string SessionLabel,
    DateTime CaptureTimeLocal,
    string? ResumableSessionUri,
    bool InitialIsFavorite = false,
    IReadOnlyList<string>? InitialTags = null,
    DateTime? InitialLabelsUpdatedUtc = null);
