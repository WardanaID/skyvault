namespace SkyVault.Core.Services;

public enum StagingCleanupDecision
{
    NoStagingFile,
    DeletedAfterCloudVerification,
    DeletedBecauseSourceVerifiedIntact,
    PreservedAsOnlyRemainingCopy,
    PreservedByCancelPolicy,
    DeferredFileLocked
}

public sealed record StagingCleanupResult(
    StagingCleanupDecision Decision,
    string? StagingPath,
    bool WasDeleted,
    string? Reason = null);
