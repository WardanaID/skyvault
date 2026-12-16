using System.Globalization;
using System.Text.Json;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public static partial class FootageTimestampResolver
{
    public static DateTime ResolveCloudFileJsonCaptureTimeUtc(
        JsonElement fileElement,
        string fileName,
        string? relativeFolderPath)
    {
        string? appCaptureLocal = null;
        string? appCaptureUtc = null;
        if (fileElement.TryGetProperty("appProperties", out var appProps) && appProps.ValueKind == JsonValueKind.Object)
        {
            if (appProps.TryGetProperty(AppPropCaptureLocalKey, out var locEl))
                appCaptureLocal = locEl.GetString();
            if (appProps.TryGetProperty(AppPropCaptureUtcKey, out var utcEl))
                appCaptureUtc = utcEl.GetString();
        }

        string? exifTime = null;
        if (fileElement.TryGetProperty("imageMediaMetadata", out var im) &&
            im.ValueKind == JsonValueKind.Object &&
            im.TryGetProperty("time", out var tEl))
        {
            exifTime = tEl.GetString();
        }

        DateTime? modifiedUtc = null;
        if (fileElement.TryGetProperty("modifiedTime", out var mtEl) &&
            DateTimeOffset.TryParse(mtEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var mto))
        {
            modifiedUtc = mto.UtcDateTime;
        }

        DateTime? createdUtc = null;
        if (fileElement.TryGetProperty("createdTime", out var ctEl) &&
            DateTimeOffset.TryParse(ctEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var cto))
        {
            createdUtc = cto.UtcDateTime;
        }

        return ResolveCloudCaptureTimeUtc(
            fileName,
            relativeFolderPath,
            appCaptureLocal,
            appCaptureUtc,
            exifTime,
            modifiedUtc,
            createdUtc,
            persistedCaptureUtc: null);
    }

    public static DateTime ResolveCloudCaptureTimeUtc(
        string? fileName,
        string? relativeFolderPath,
        string? appPropCaptureLocal,
        string? appPropCaptureUtc,
        string? exifImageTime,
        DateTime? driveModifiedUtc,
        DateTime? driveCreatedUtc,
        DateTime? persistedCaptureUtc)
    {
        // 1. Explicit SkyVault capture metadata persisted in Google Drive appProperties
        if (!string.IsNullOrWhiteSpace(appPropCaptureLocal) &&
            DateTimeOffset.TryParse(appPropCaptureLocal, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedAppLocal) &&
            IsPlausibleCaptureTime(parsedAppLocal.UtcDateTime))
        {
            return parsedAppLocal.UtcDateTime;
        }

        if (!string.IsNullOrWhiteSpace(appPropCaptureUtc) &&
            DateTimeOffset.TryParse(appPropCaptureUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedAppUtc) &&
            IsPlausibleCaptureTime(parsedAppUtc.UtcDateTime))
        {
            return parsedAppUtc.UtcDateTime;
        }

        // 2. Camera timestamp embedded directly in the filename (e.g. DJI_20261128164210_0043_D.MP4)
        if (TryExtractTimestampFromFileName(fileName, out var nameLocal))
        {
            return nameLocal.ToUniversalTime();
        }

        // 3. Camera EXIF DateTimeOriginal extracted by Google Drive (for .JPG / .JPEG / .DNG)
        if (TryParseExifMetadataTime(exifImageTime, out var exifUtc))
        {
            return exifUtc;
        }

        // 4. Pick the earliest plausible timestamp among persisted DB record, Drive modifiedTime, and Drive createdTime.
        //    Note: Google Drive sets createdTime to the upload/sync timestamp by default, whereas tools like Rclone
        //    and Drive Desktop preserve the original capture timestamp in modifiedTime (so modifiedTime < createdTime).
        DateTime? earliestUtc = null;
        ConsiderCandidateUtc(ref earliestUtc, persistedCaptureUtc);
        ConsiderCandidateUtc(ref earliestUtc, driveModifiedUtc);
        ConsiderCandidateUtc(ref earliestUtc, driveCreatedUtc);

        DateTime chosenUtc = earliestUtc ?? DateTime.UtcNow;

        // 5. If SkyVault placed the file inside a capture-date folder (".../2026/2026-11-21" or ".../2026-11-28 - Session")
        //    and Drive's timestamp is a later calendar day (because an older upload stamped sync time), restore the folder's capture date.
        if (TryExtractDateFromFolderPath(relativeFolderPath, out var folderDate))
        {
            DateOnly candidateLocalDate = DateOnly.FromDateTime(chosenUtc.ToLocalTime());
            if (candidateLocalDate > folderDate)
            {
                return BuildFolderCaptureDateTimeLocal(folderDate).ToUniversalTime();
            }
        }

        return chosenUtc;
    }

    public static DateTime HealCloudRecordCaptureTimeUtc(
        CloudFileRecord record,
        DateTime? existingCloudCaptureUtc = null,
        DateTime? knownUploadJobCaptureLocal = null,
        string? cachedCompanionSrtPath = null)
    {
        if (TryExtractTimestampFromFileName(record.Name, out var fromName))
        {
            return fromName.ToUniversalTime();
        }

        if (!string.IsNullOrWhiteSpace(cachedCompanionSrtPath) &&
            TryExtractTimestampFromSrtFile(cachedCompanionSrtPath, out var fromSrt))
        {
            return fromSrt.ToUniversalTime();
        }

        // Exact capture time recorded in upload_jobs when SkyVault originally queued the local SD card clip
        if (knownUploadJobCaptureLocal.HasValue && IsPlausibleCaptureTime(knownUploadJobCaptureLocal.Value))
        {
            DateTime jobLocal = NormalizeLocalCaptureTime(knownUploadJobCaptureLocal.Value);
            if (!TryExtractDateFromFolderPath(record.RelativeFolderPath, out var fDate) ||
                DateOnly.FromDateTime(jobLocal) <= fDate)
            {
                return jobLocal.ToUniversalTime();
            }
        }

        DateTime? bestUtc = null;
        ConsiderCandidateUtc(ref bestUtc, record.CaptureTimeUtc);
        ConsiderCandidateUtc(ref bestUtc, existingCloudCaptureUtc);

        DateTime chosenUtc = bestUtc ?? NormalizeUtcCaptureTime(record.CaptureTimeUtc);

        if (TryExtractDateFromFolderPath(record.RelativeFolderPath, out var folderDate))
        {
            DateOnly chosenLocalDate = DateOnly.FromDateTime(chosenUtc.ToLocalTime());
            if (chosenLocalDate > folderDate)
            {
                return BuildFolderCaptureDateTimeLocal(folderDate).ToUniversalTime();
            }
        }

        return chosenUtc;
    }

    public static DateTime MergeLocalAndCloudCaptureTimeLocal(
        DateTime localCaptureTime,
        CloudFileRecord matchedCloud,
        string? companionSrtPath = null)
    {
        if (TryExtractTimestampFromFileName(matchedCloud.Name, out var cloudNameLocal))
        {
            return cloudNameLocal;
        }

        DateTime normalizedLocal = NormalizeLocalCaptureTime(localCaptureTime);
        DateTime cloudLocal = HealCloudRecordCaptureTimeUtc(matchedCloud, cachedCompanionSrtPath: companionSrtPath).ToLocalTime();

        bool localValid = IsPlausibleCaptureTime(normalizedLocal);
        bool cloudValid = IsPlausibleCaptureTime(cloudLocal);

        if (localValid && !cloudValid) return normalizedLocal;
        if (!localValid && cloudValid) return cloudLocal;
        if (!localValid) return normalizedLocal;

        DateOnly localDay = DateOnly.FromDateTime(normalizedLocal);
        DateOnly cloudDay = DateOnly.FromDateTime(cloudLocal);

        // Same capture day: prefer local SD/Watched file because it holds exact camera HH:mm:ss
        if (localDay == cloudDay)
        {
            return normalizedLocal;
        }

        // Different days: capture always precedes any copy/download/upload/sync, so the earlier date is the capture date
        return normalizedLocal <= cloudLocal ? normalizedLocal : cloudLocal;
    }

    private static void ConsiderCandidateUtc(ref DateTime? currentEarliestUtc, DateTime? candidate)
    {
        if (!candidate.HasValue) return;
        DateTime utc = NormalizeUtcCaptureTime(candidate.Value);
        if (!IsPlausibleCaptureTime(utc)) return;

        if (!currentEarliestUtc.HasValue || utc < currentEarliestUtc.Value)
        {
            currentEarliestUtc = utc;
        }
    }
}
