using System.Globalization;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public sealed class FootageComparisonEngine
{
    public List<UnifiedFootageItem> BuildUnifiedCatalog(
        IReadOnlyList<ScannedLocalFootage> localItems,
        IReadOnlyList<CloudFileRecord> cloudFiles,
        IReadOnlyList<UploadJobRecord> activeJobs)
    {
        var unified = new List<UnifiedFootageItem>(localItems.Count + cloudFiles.Count);

        // Filter out standalone .srt/.lrf files from primary cloud display while indexing Primary Cloud Files by (SizeBytes, Md5)
        var primaryCloudFiles = cloudFiles
            .Where(c => !c.IsTrashed && IsPrimaryCloudMedia(c.Name, c.MimeType))
            .ToList();

        var cloudLookup = new Dictionary<(long Size, string Md5), List<CloudFileRecord>>();
        foreach (var cf in primaryCloudFiles)
        {
            if (cf.SizeBytes <= 0 || string.IsNullOrWhiteSpace(cf.Md5Checksum)) continue;
            var key = (cf.SizeBytes, cf.Md5Checksum.ToLowerInvariant());
            if (!cloudLookup.TryGetValue(key, out var bucket))
            {
                bucket = [];
                cloudLookup[key] = bucket;
            }
            bucket.Add(cf);
        }

        var jobsByPath = activeJobs
            .Where(j => !string.IsNullOrWhiteSpace(j.SourcePath))
            .GroupBy(j => j.SourcePath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var matchedCloudIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var local in localItems)
        {
            string normalizedMd5 = (local.Md5Checksum ?? string.Empty).ToLowerInvariant();
            CloudFileRecord? matchedCloud = null;

            if (local.SizeBytes > 0 && !string.IsNullOrWhiteSpace(normalizedMd5) &&
                cloudLookup.TryGetValue((local.SizeBytes, normalizedMd5), out var candidates) &&
                candidates.Count > 0)
            {
                matchedCloud = candidates[0];
                foreach (var c in candidates)
                {
                    matchedCloudIds.Add(c.DriveFileId);
                }
            }

            if (matchedCloud is not null)
            {
                DateTime mergedCaptureLocal = FootageTimestampResolver.MergeLocalAndCloudCaptureTimeLocal(
                    local.CaptureTimeLocal,
                    matchedCloud,
                    local.CompanionSrtPath);

                unified.Add(new UnifiedFootageItem
                {
                    UniqueKey = $"BOTH::{local.PrimaryFilePath}::{matchedCloud.DriveFileId}",
                    FileName = local.FileName,
                    BaseName = local.BaseName,
                    MediaType = local.MediaType,
                    SizeBytes = local.SizeBytes,
                    CaptureTimeLocal = mergedCaptureLocal,
                    Md5Checksum = normalizedMd5,
                    LocalFilePath = local.PrimaryFilePath,
                    LocalDriveRoot = local.SourceRoot,
                    LocalVolumeId = local.VolumeId,
                    LocalRelativePath = local.RelativePath,
                    LocalLastWriteUtcTicks = local.LastWriteUtcTicks,
                    CompanionThumbPath = local.CompanionThumbPath,
                    LocalSrtPath = local.CompanionSrtPath,
                    LocalProxyPath = local.CompanionProxyPath,
                    IsRemovableSource = local.IsRemovableDrive,
                    CloudFileId = matchedCloud.DriveFileId,
                    CloudAccountId = matchedCloud.AccountId,
                    CloudAccountEmail = matchedCloud.AccountEmail,
                    CloudFolderPath = matchedCloud.RelativeFolderPath,
                    CloudWebViewLink = matchedCloud.WebViewLink,
                    CloudMd5Checksum = matchedCloud.Md5Checksum.ToLowerInvariant(),
                    CloudHasCompanionSrt = matchedCloud.HasCompanionSrt,
                    ThumbnailPath = matchedCloud.ThumbnailCachePath,
                    Width = matchedCloud.Width,
                    Height = matchedCloud.Height,
                    DurationMs = matchedCloud.DurationMs,
                    FrameRate = matchedCloud.FrameRate,
                    SyncStatus = FootageSyncStatus.SyncedBoth,
                    UploadProgressPercent = 100.0,
                    SessionLabel = ExtractSessionLabelFromCloudPath(matchedCloud.RelativeFolderPath)
                });
            }
            else
            {
                jobsByPath.TryGetValue(local.PrimaryFilePath, out var activeJob);
                var status = activeJob?.Status is FootageSyncStatus.Staging
                    or FootageSyncStatus.Queued
                    or FootageSyncStatus.Uploading
                    or FootageSyncStatus.Paused
                    or FootageSyncStatus.Error
                    ? activeJob.Status
                    : FootageSyncStatus.LocalOnly;

                unified.Add(new UnifiedFootageItem
                {
                    UniqueKey = $"LOCAL::{local.PrimaryFilePath}",
                    FileName = local.FileName,
                    BaseName = local.BaseName,
                    MediaType = local.MediaType,
                    SizeBytes = local.SizeBytes,
                    CaptureTimeLocal = local.CaptureTimeLocal,
                    Md5Checksum = normalizedMd5,
                    LocalFilePath = local.PrimaryFilePath,
                    LocalDriveRoot = local.SourceRoot,
                    LocalVolumeId = local.VolumeId,
                    LocalRelativePath = local.RelativePath,
                    LocalLastWriteUtcTicks = local.LastWriteUtcTicks,
                    CompanionThumbPath = local.CompanionThumbPath,
                    LocalSrtPath = local.CompanionSrtPath,
                    LocalProxyPath = local.CompanionProxyPath,
                    StagingFilePath = activeJob?.StagingPath,
                    IsRemovableSource = local.IsRemovableDrive,
                    SyncStatus = status,
                    UploadProgressPercent = activeJob?.ProgressPercent ?? 0.0,
                    SessionLabel = activeJob?.SessionLabel,
                    StatusMessage = activeJob?.ErrorMessage
                });
            }
        }

        // Add Cloud-Only footage (present in Google Drive, not on any mounted SD card or watched local folder)
        foreach (var cf in primaryCloudFiles)
        {
            if (matchedCloudIds.Contains(cf.DriveFileId)) continue;

            DateTime cloudCaptureLocal = FootageTimestampResolver.HealCloudRecordCaptureTimeUtc(cf).ToLocalTime();

            unified.Add(new UnifiedFootageItem
            {
                UniqueKey = $"CLOUD::{cf.DriveFileId}",
                FileName = cf.Name,
                BaseName = Path.GetFileNameWithoutExtension(cf.Name),
                MediaType = ClassifyCloudMediaType(cf.Name, cf.MimeType),
                SizeBytes = cf.SizeBytes,
                CaptureTimeLocal = cloudCaptureLocal,
                Md5Checksum = cf.Md5Checksum.ToLowerInvariant(),
                CloudFileId = cf.DriveFileId,
                CloudAccountId = cf.AccountId,
                CloudAccountEmail = cf.AccountEmail,
                CloudFolderPath = cf.RelativeFolderPath,
                CloudWebViewLink = cf.WebViewLink,
                CloudMd5Checksum = cf.Md5Checksum.ToLowerInvariant(),
                CloudHasCompanionSrt = cf.HasCompanionSrt,
                ThumbnailPath = cf.ThumbnailCachePath,
                Width = cf.Width,
                Height = cf.Height,
                DurationMs = cf.DurationMs,
                FrameRate = cf.FrameRate,
                SyncStatus = FootageSyncStatus.CloudOnly,
                UploadProgressPercent = 100.0,
                SessionLabel = ExtractSessionLabelFromCloudPath(cf.RelativeFolderPath)
            });
        }

        return unified
            .OrderByDescending(i => i.CaptureTimeLocal)
            .ThenBy(i => i.FileName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public List<DateTimelineGroup> BuildTimelineGroups(
        IEnumerable<UnifiedFootageItem> catalog,
        TimelineFilterMode statusFilter = TimelineFilterMode.All,
        MediaFilterMode mediaFilter = MediaFilterMode.AllMedia,
        string? accountIdFilter = null,
        string? searchQuery = null,
        string languageCode = "id-ID")
    {
        var query = catalog.AsEnumerable();

        query = statusFilter switch
        {
            TimelineFilterMode.PendingUpload => query.Where(i => i.IsPendingUpload || i.IsActivelyTransferring),
            TimelineFilterMode.SyncedCloud => query.Where(i => i.IsSyncedSafe),
            TimelineFilterMode.OnSdCard => query.Where(i => i.HasLocalSource),
            _ => query
        };

        query = mediaFilter switch
        {
            MediaFilterMode.VideosOnly => query.Where(i => i.MediaType == FootageMediaType.Video),
            MediaFilterMode.PhotosAndRawOnly => query.Where(i => i.MediaType is FootageMediaType.Photo or FootageMediaType.RawPhoto),
            _ => query
        };

        if (!string.IsNullOrWhiteSpace(accountIdFilter))
        {
            query = query.Where(i => string.Equals(i.CloudAccountId, accountIdFilter, StringComparison.Ordinal));
        }

        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            var tokens = searchQuery.Trim().Split([' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (tokens.Length > 0)
            {
                var searchCulture = languageCode.StartsWith("id", StringComparison.OrdinalIgnoreCase)
                    ? new CultureInfo("id-ID")
                    : new CultureInfo("en-US");

                query = query.Where(i =>
                {
                    string dateIso = i.CaptureTimeLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    string dateLocalized = i.CaptureTimeLocal.ToString("dddd dd MMM yyyy", searchCulture);
                    return tokens.All(token =>
                        i.FileName.Contains(token, StringComparison.OrdinalIgnoreCase) ||
                        (i.LocationName?.Contains(token, StringComparison.OrdinalIgnoreCase) ?? false) ||
                        (i.SessionLabel?.Contains(token, StringComparison.OrdinalIgnoreCase) ?? false) ||
                        (i.CloudFolderPath?.Contains(token, StringComparison.OrdinalIgnoreCase) ?? false) ||
                        (i.CloudAccountEmail?.Contains(token, StringComparison.OrdinalIgnoreCase) ?? false) ||
                        i.Tags.Any(t => t.Contains(token, StringComparison.OrdinalIgnoreCase)) ||
                        dateIso.Contains(token, StringComparison.OrdinalIgnoreCase) ||
                        dateLocalized.Contains(token, StringComparison.OrdinalIgnoreCase));
                });
            }
        }

        var culture = languageCode.StartsWith("id", StringComparison.OrdinalIgnoreCase)
            ? new CultureInfo("id-ID")
            : new CultureInfo("en-US");

        var groups = query
            .GroupBy(i => DateOnly.FromDateTime(i.CaptureTimeLocal))
            .OrderByDescending(g => g.Key)
            .Select(g =>
            {
                var dt = g.Key.ToDateTime(TimeOnly.MinValue);
                var sessionNames = g
                    .Select(x => x.SessionLabel)
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                string dateText = dt.ToString("dddd, dd MMM yyyy", culture);
                string header = sessionNames.Count > 0
                    ? $"{dateText}  |  {string.Join(", ", sessionNames)}"
                    : dateText;

                var group = new DateTimelineGroup
                {
                    Date = g.Key,
                    DateHeader = header
                };

                foreach (var item in g.OrderByDescending(x => x.CaptureTimeLocal))
                {
                    group.Items.Add(item);
                }

                group.RefreshMetadata(languageCode);

                return group;
            })
            .ToList();

        return groups;
    }

    public static void PropagateSameFlightLocations(IList<UnifiedFootageItem> catalog)
    {
        var geolocatedByDate = catalog
            .Where(i => !string.IsNullOrWhiteSpace(i.LocationName))
            .GroupBy(i => DateOnly.FromDateTime(i.CaptureTimeLocal))
            .ToDictionary(g => g.Key, g => g.ToList());

        if (geolocatedByDate.Count == 0) return;

        foreach (var item in catalog)
        {
            if (!string.IsNullOrWhiteSpace(item.LocationName) || item.HasSrt)
            {
                continue;
            }

            var date = DateOnly.FromDateTime(item.CaptureTimeLocal);
            if (!geolocatedByDate.TryGetValue(date, out var siblings))
            {
                continue;
            }

            UnifiedFootageItem? closest = null;
            double minHours = 3.0001;
            foreach (var sib in siblings)
            {
                double diffHours = Math.Abs((item.CaptureTimeLocal - sib.CaptureTimeLocal).TotalHours);
                if (diffHours <= 3.0 && diffHours < minHours)
                {
                    minHours = diffHours;
                    closest = sib;
                }
            }

            if (closest is not null)
            {
                item.Latitude = closest.Latitude;
                item.Longitude = closest.Longitude;
                item.LocationName = closest.LocationName;
            }
        }
    }

    public static void UpdateRemovableDriveMetrics(
        IEnumerable<RemovableDriveSummary> drives,
        IReadOnlyList<UnifiedFootageItem> catalog)
    {
        foreach (var drive in drives)
        {
            var onDrive = catalog
                .Where(i => !string.IsNullOrWhiteSpace(i.LocalFilePath) &&
                            i.LocalFilePath.StartsWith(drive.DriveRoot, StringComparison.OrdinalIgnoreCase))
                .ToList();

            drive.TotalClips = onDrive.Count;
            drive.SyncedClips = onDrive.Count(i => i.SyncStatus == FootageSyncStatus.SyncedBoth);
            drive.SyncedBytes = onDrive.Where(i => i.SyncStatus == FootageSyncStatus.SyncedBoth).Sum(i => i.SizeBytes);
            drive.PendingClips = onDrive.Count(i => i.SyncStatus != FootageSyncStatus.SyncedBoth);
            drive.PendingBytes = onDrive.Where(i => i.SyncStatus != FootageSyncStatus.SyncedBoth).Sum(i => i.SizeBytes);
        }
    }

    private static bool IsPrimaryCloudMedia(string name, string mimeType)
    {
        var ext = Path.GetExtension(name);
        if (ext.Equals(".srt", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".lrf", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".lrv", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".thm", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".mov", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".dng", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return mimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ||
               mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
    }

    private static FootageMediaType ClassifyCloudMediaType(string name, string mimeType)
    {
        var ext = Path.GetExtension(name);
        if (ext.Equals(".dng", StringComparison.OrdinalIgnoreCase)) return FootageMediaType.RawPhoto;
        if (ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)) return FootageMediaType.Photo;
        if (mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return FootageMediaType.Photo;
        return FootageMediaType.Video;
    }

    private static string? ExtractSessionLabelFromCloudPath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return null;
        var leaf = Path.GetFileName(relativePath.TrimEnd('/', '\\'));
        int dashIdx = leaf.IndexOf(" - ", StringComparison.Ordinal);
        if (dashIdx > 0 && dashIdx + 3 < leaf.Length)
        {
            return leaf[(dashIdx + 3)..].Trim();
        }
        return null;
    }
}
