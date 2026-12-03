using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

/// <summary>
/// Resolves and preserves original media capture timestamps ("tanggal diambil") across local scanning,
/// Google Drive resumable uploads, cloud index synchronization, and SQLite persistence so footage
/// never shifts to its upload/sync date ("tanggal sinkron") on the Timeline.
/// </summary>
public static partial class FootageTimestampResolver
{
    public static readonly DateTime MinPlausibleCaptureDate = new(2010, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public const string AppPropCaptureUtcKey = "captureUtc";
    public const string AppPropCaptureLocalKey = "captureLocal";

    [GeneratedRegex(
        @"(?:DJI_|PTSC_|ATOM_|VID_|IMG_|PXL_|GX|GOPR|MOV_|DSC_)?(?<y>20\d{2})[-_]?(?<m>0[1-9]|1[0-2])[-_]?(?<d>0[1-9]|[12]\d|3[01])[-_T ]?(?<hh>[01]\d|2[0-3])[-_]?(?<mm>[0-5]\d)[-_]?(?<ss>[0-5]\d)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex FileNameTimestampRegex();

    [GeneratedRegex(
        @"\b(?<y>20\d{2})[-/:](?<m>0[1-9]|1[0-2])[-/:](?<d>0[1-9]|[12]\d|3[01])\s+(?<hh>[01]\d|2[0-3]):(?<mm>[0-5]\d):(?<ss>[0-5]\d)",
        RegexOptions.Compiled)]
    private static partial Regex SrtEmbeddedTimestampRegex();

    [GeneratedRegex(
        @"^(?<y>20\d{2})-(?<m>0[1-9]|1[0-2])-(?<d>0[1-9]|[12]\d|3[01])(?:\s*-\s*.+)?$",
        RegexOptions.Compiled)]
    private static partial Regex ArchiveDateFolderSegmentRegex();

    public static bool IsPlausibleCaptureTime(DateTime dt)
    {
        if (dt == default) return false;
        DateTime utc = dt.Kind == DateTimeKind.Utc ? dt : NormalizeLocalCaptureTime(dt).ToUniversalTime();
        return utc >= MinPlausibleCaptureDate && utc <= DateTime.UtcNow.AddDays(2);
    }

    public static DateTime NormalizeLocalCaptureTime(DateTime dt) => dt.Kind switch
    {
        DateTimeKind.Local => dt,
        DateTimeKind.Utc => dt.ToLocalTime(),
        _ => DateTime.SpecifyKind(dt, DateTimeKind.Local)
    };

    public static DateTime NormalizeUtcCaptureTime(DateTime dt) => dt.Kind switch
    {
        DateTimeKind.Utc => dt,
        DateTimeKind.Local => dt.ToUniversalTime(),
        _ => DateTime.SpecifyKind(dt, DateTimeKind.Local).ToUniversalTime()
    };

    public static (string Rfc3339Utc, string AppPropUtc, string AppPropLocal) FormatDriveCaptureMetadata(DateTime captureTimeLocal)
    {
        DateTime local = NormalizeLocalCaptureTime(captureTimeLocal);
        DateTime utc = local.ToUniversalTime();
        var localOffset = new DateTimeOffset(local);

        string rfc3339Utc = utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        string appPropUtc = utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        string appPropLocal = localOffset.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
        return (rfc3339Utc, appPropUtc, appPropLocal);
    }

    public static bool TryExtractTimestampFromFileName(string? fileName, out DateTime captureTimeLocal)
    {
        captureTimeLocal = default;
        if (string.IsNullOrWhiteSpace(fileName)) return false;

        string stem = Path.GetFileNameWithoutExtension(fileName);
        var match = FileNameTimestampRegex().Match(stem);
        if (!match.Success) return false;

        if (TryBuildValidatedLocalDateTime(
                match.Groups["y"].Value,
                match.Groups["m"].Value,
                match.Groups["d"].Value,
                match.Groups["hh"].Value,
                match.Groups["mm"].Value,
                match.Groups["ss"].Value,
                out var parsed))
        {
            captureTimeLocal = parsed;
            return true;
        }

        return false;
    }

    public static bool TryExtractTimestampFromSrtFile(string? srtFilePath, out DateTime captureTimeLocal)
    {
        captureTimeLocal = default;
        if (string.IsNullOrWhiteSpace(srtFilePath) || !File.Exists(srtFilePath)) return false;

        try
        {
            foreach (var line in File.ReadLines(srtFilePath).Take(36))
            {
                if (TryExtractTimestampFromSrtLine(line, out captureTimeLocal))
                {
                    return true;
                }
            }
        }
        catch
        {
            // Ignore unreadable sidecar
        }

        return false;
    }

    public static bool TryExtractTimestampFromSrtContent(string? srtContent, out DateTime captureTimeLocal)
    {
        captureTimeLocal = default;
        if (string.IsNullOrWhiteSpace(srtContent)) return false;

        using var reader = new StringReader(srtContent);
        for (int i = 0; i < 36; i++)
        {
            string? line = reader.ReadLine();
            if (line is null) break;
            if (TryExtractTimestampFromSrtLine(line, out captureTimeLocal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryExtractTimestampFromSrtLine(string line, out DateTime captureTimeLocal)
    {
        captureTimeLocal = default;
        if (string.IsNullOrWhiteSpace(line)) return false;

        var m = SrtEmbeddedTimestampRegex().Match(line);
        if (!m.Success) return false;

        return TryBuildValidatedLocalDateTime(
            m.Groups["y"].Value,
            m.Groups["m"].Value,
            m.Groups["d"].Value,
            m.Groups["hh"].Value,
            m.Groups["mm"].Value,
            m.Groups["ss"].Value,
            out captureTimeLocal);
    }

    public static bool TryParseExifMetadataTime(string? rawExifTime, out DateTime captureTimeUtc)
    {
        captureTimeUtc = default;
        if (string.IsNullOrWhiteSpace(rawExifTime)) return false;

        string trimmed = rawExifTime.Trim();

        // Standard EXIF DateTimeOriginal format returned by Google Drive imageMediaMetadata.time: "yyyy:MM:dd HH:mm:ss"
        string[] exifLocalFormats =
        [
            "yyyy:MM:dd HH:mm:ss",
            "yyyy:MM:dd HH:mm:ss.fff",
            "yyyy-MM-dd HH:mm:ss",
            "yyyy-MM-dd HH:mm:ss.fff"
        ];

        if (DateTime.TryParseExact(
                trimmed,
                exifLocalFormats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal,
                out var localExif) &&
            IsPlausibleCaptureTime(localExif))
        {
            captureTimeUtc = localExif.ToUniversalTime();
            return true;
        }

        // EXIF with explicit timezone offset, e.g. "2026:11:28 16:42:10+07:00" or ISO 8601
        if (trimmed.Length >= 19 && trimmed[4] == ':' && trimmed[7] == ':')
        {
            string normalizedIso = $"{trimmed[..4]}-{trimmed.Substring(5, 2)}-{trimmed[8..]}";
            if (DateTimeOffset.TryParse(normalizedIso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dtoColon) &&
                IsPlausibleCaptureTime(dtoColon.UtcDateTime))
            {
                captureTimeUtc = dtoColon.UtcDateTime;
                return true;
            }
        }

        if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dto) &&
            IsPlausibleCaptureTime(dto.UtcDateTime))
        {
            captureTimeUtc = dto.UtcDateTime;
            return true;
        }

        return false;
    }

    public static bool TryExtractDateFromFolderPath(string? folderPath, out DateOnly folderDate)
    {
        folderDate = default;
        if (string.IsNullOrWhiteSpace(folderPath)) return false;

        string[] segments = folderPath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (int i = segments.Length - 1; i >= 0; i--)
        {
            var m = ArchiveDateFolderSegmentRegex().Match(segments[i]);
            if (!m.Success) continue;

            if (int.TryParse(m.Groups["y"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int y) &&
                int.TryParse(m.Groups["m"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int mo) &&
                int.TryParse(m.Groups["d"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int d))
            {
                try
                {
                    var candidate = new DateOnly(y, mo, d);
                    if (candidate >= new DateOnly(2010, 1, 1) &&
                        candidate <= DateOnly.FromDateTime(DateTime.Now.AddDays(2)))
                    {
                        folderDate = candidate;
                        return true;
                    }
                }
                catch
                {
                    // Invalid calendar day (e.g. Feb 31)
                }
            }
        }

        return false;
    }

    public static DateTime ExtractLocalFileCaptureTime(FileInfo fileInfo, string? companionSrtPath = null)
    {
        if (TryExtractTimestampFromFileName(fileInfo.Name, out var fromName))
        {
            return fromName;
        }

        if (!string.IsNullOrWhiteSpace(companionSrtPath) &&
            TryExtractTimestampFromSrtFile(companionSrtPath, out var fromSrt))
        {
            return fromSrt;
        }

        DateTime writeTime = fileInfo.LastWriteTime;
        DateTime createTime = fileInfo.CreationTime;
        DateTime fsLocal = (createTime > new DateTime(2010, 1, 1) && createTime < writeTime)
            ? createTime
            : writeTime;
        fsLocal = NormalizeLocalCaptureTime(fsLocal);

        // If the file resides inside an archive date folder (e.g. downloaded from Drive into "2026-11-21")
        // and its filesystem timestamp is a later day (the download/copy day), snap to the archive folder's capture date.
        if (TryExtractDateFromFolderPath(fileInfo.DirectoryName, out var folderDate) &&
            DateOnly.FromDateTime(fsLocal) > folderDate)
        {
            return BuildFolderCaptureDateTimeLocal(folderDate);
        }

        return fsLocal;
    }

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

    private static DateTime BuildFolderCaptureDateTimeLocal(DateOnly date)
    {
        // Noon local time keeps DateOnly invariant across minor timezone offsets and aligns with same-day flight grouping
        return new DateTime(date.Year, date.Month, date.Day, 12, 0, 0, DateTimeKind.Local);
    }

    private static bool TryBuildValidatedLocalDateTime(
        string yearStr,
        string monthStr,
        string dayStr,
        string hourStr,
        string minStr,
        string secStr,
        out DateTime result)
    {
        result = default;
        if (!int.TryParse(yearStr, NumberStyles.None, CultureInfo.InvariantCulture, out int y) ||
            !int.TryParse(monthStr, NumberStyles.None, CultureInfo.InvariantCulture, out int mo) ||
            !int.TryParse(dayStr, NumberStyles.None, CultureInfo.InvariantCulture, out int d) ||
            !int.TryParse(hourStr, NumberStyles.None, CultureInfo.InvariantCulture, out int hh) ||
            !int.TryParse(minStr, NumberStyles.None, CultureInfo.InvariantCulture, out int mm) ||
            !int.TryParse(secStr, NumberStyles.None, CultureInfo.InvariantCulture, out int ss))
        {
            return false;
        }

        try
        {
            var candidate = new DateTime(y, mo, d, hh, mm, ss, DateTimeKind.Local);
            if (!IsPlausibleCaptureTime(candidate)) return false;
            result = candidate;
            return true;
        }
        catch
        {
            return false;
        }
    }
}
