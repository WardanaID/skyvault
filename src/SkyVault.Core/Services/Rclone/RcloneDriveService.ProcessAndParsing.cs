using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SkyVault.Core.Localization;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public sealed partial class RcloneDriveService
{
    public static List<CloudFileRecord> ParseLsJsonRecords(
        string lsJsonOutput,
        string accountId,
        string accountEmail,
        string rootFolderName)
    {
        var results = new List<CloudFileRecord>();
        if (string.IsNullOrWhiteSpace(lsJsonOutput)) return results;

        using var doc = JsonDocument.Parse(lsJsonOutput);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return results;

        var srtKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rawEntries = new List<(string Id, string Name, string RelFolder, string MimeType, long Size, string Md5, DateTime ModUtc)>();

        foreach (var el in doc.RootElement.EnumerateArray())
        {
            bool isDir = el.TryGetProperty("IsDir", out var dirProp) && dirProp.ValueKind == JsonValueKind.True;
            if (isDir) continue;

            string name = el.TryGetProperty("Name", out var nEl) ? nEl.GetString() ?? "" : "";
            string relPath = el.TryGetProperty("Path", out var pEl) ? pEl.GetString() ?? name : name;
            string parentRel = Path.GetDirectoryName(relPath)?.Replace('\\', '/') ?? string.Empty;
            string fullFolder = string.IsNullOrWhiteSpace(parentRel) ? rootFolderName : $"{rootFolderName}/{parentRel}";

            if (name.EndsWith(".srt", StringComparison.OrdinalIgnoreCase))
            {
                srtKeys.Add($"{fullFolder}::{Path.GetFileNameWithoutExtension(name)}");
                continue;
            }

            long size = el.TryGetProperty("Size", out var sEl) && sEl.TryGetInt64(out var sv) ? sv : 0;
            if (size <= 0) continue;

            string md5 = ExtractMd5FromElement(el);
            if (string.IsNullOrWhiteSpace(md5)) continue;

            string id = el.TryGetProperty("ID", out var idEl) ? idEl.GetString() ?? $"{accountId}_{relPath}" : $"{accountId}_{relPath}";
            string mime = el.TryGetProperty("MimeType", out var mEl) ? mEl.GetString() ?? "" : "";
            DateTime modUtc = el.TryGetProperty("ModTime", out var mtEl) && DateTimeOffset.TryParse(mtEl.GetString(), out var dto)
                ? dto.UtcDateTime
                : DateTime.UtcNow;

            rawEntries.Add((id, name, fullFolder, mime, size, md5, modUtc));
        }

        foreach (var entry in rawEntries)
        {
            string baseName = Path.GetFileNameWithoutExtension(entry.Name);
            results.Add(new CloudFileRecord
            {
                DriveFileId = entry.Id,
                AccountId = accountId,
                AccountEmail = accountEmail,
                Name = entry.Name,
                RelativeFolderPath = entry.RelFolder,
                MimeType = entry.MimeType,
                SizeBytes = entry.Size,
                Md5Checksum = entry.Md5,
                CaptureTimeUtc = FootageTimestampResolver.ResolveCloudCaptureTimeUtc(
                    entry.Name,
                    entry.RelFolder,
                    appPropCaptureLocal: null,
                    appPropCaptureUtc: null,
                    exifImageTime: null,
                    driveModifiedUtc: entry.ModUtc,
                    driveCreatedUtc: null,
                    persistedCaptureUtc: null),
                WebViewLink = CloudStreamService.IsRealGoogleDriveFileId(entry.Id) ? $"https://drive.google.com/file/d/{entry.Id}/view" : null,
                HasCompanionSrt = srtKeys.Contains($"{entry.RelFolder}::{baseName}"),
                IsTrashed = false
            });
        }

        return results;
    }

    public static bool TryParseRcloneStatsJsonLine(string jsonLine, out long bytesSent, out double speedBytesPerSec)
        => TryParseRcloneStatsJsonLine(jsonLine, out bytesSent, out speedBytesPerSec, out _);

    public static bool TryParseRcloneStatsJsonLine(
        string jsonLine,
        out long bytesSent,
        out double speedBytesPerSec,
        out double? etaSeconds)
    {
        bytesSent = 0;
        speedBytesPerSec = 0;
        etaSeconds = null;
        if (string.IsNullOrWhiteSpace(jsonLine) || !jsonLine.TrimStart().StartsWith('{')) return false;

        try
        {
            using var doc = JsonDocument.Parse(jsonLine);
            if (!doc.RootElement.TryGetProperty("stats", out var stats) || stats.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (stats.TryGetProperty("bytes", out var bEl) && bEl.TryGetInt64(out var b))
            {
                bytesSent = b;
            }

            if (stats.TryGetProperty("speed", out var sEl) && sEl.TryGetDouble(out var topSpd) && topSpd > 0.1)
            {
                speedBytesPerSec = topSpd;
            }

            if (stats.TryGetProperty("eta", out var etaEl) && etaEl.ValueKind == JsonValueKind.Number && etaEl.TryGetDouble(out var topEta) && topEta >= 0)
            {
                etaSeconds = topEta;
            }

            if (stats.TryGetProperty("transferring", out var trArr) &&
                trArr.ValueKind == JsonValueKind.Array &&
                trArr.GetArrayLength() > 0)
            {
                var first = trArr[0];
                if (first.TryGetProperty("bytes", out var tbEl) && tbEl.TryGetInt64(out var tb) && tb >= 0)
                {
                    bytesSent = tb;
                }

                if (first.TryGetProperty("speed", out var tsEl) && tsEl.TryGetDouble(out var trSpd) && trSpd > 0.1)
                {
                    speedBytesPerSec = trSpd;
                }
                else if (speedBytesPerSec <= 0.1 &&
                         first.TryGetProperty("speedAvg", out var saEl) &&
                         saEl.TryGetDouble(out var avgSpd) && avgSpd > 0.1)
                {
                    speedBytesPerSec = avgSpd;
                }

                if (first.TryGetProperty("eta", out var tEtaEl) && tEtaEl.ValueKind == JsonValueKind.Number && tEtaEl.TryGetDouble(out var trEta) && trEta >= 0)
                {
                    etaSeconds = trEta;
                }
            }

            if (speedBytesPerSec <= 0.1 &&
                bytesSent > 0 &&
                stats.TryGetProperty("elapsedTime", out var elTime) &&
                elTime.TryGetDouble(out var sec) &&
                sec > 0.05)
            {
                speedBytesPerSec = bytesSent / sec;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task RunUploadWithJsonStatsAsync(
        string rcloneExe,
        List<string> args,
        long totalBytes,
        Action<(long Bytes, double Speed)>? onProgress,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = rcloneExe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = new Process { StartInfo = psi };
        var errorTail = new StringBuilder();

        try
        {
            proc.Start();
            using var reg = ct.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            });

            Task<string> drainStdOut = proc.StandardOutput.ReadToEndAsync(ct);

            while (await proc.StandardError.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (TryParseRcloneStatsJsonLine(line, out long sent, out double spd))
                {
                    long clamped = totalBytes > 0 ? Math.Min(totalBytes, sent) : sent;
                    onProgress?.Invoke((clamped, spd));
                }
                else if (line.Contains("\"level\":\"error\"", StringComparison.OrdinalIgnoreCase))
                {
                    errorTail.AppendLine(line);
                }
            }

            await Task.WhenAll(drainStdOut, proc.WaitForExitAsync(ct)).ConfigureAwait(false);
            if (proc.ExitCode != 0)
            {
                ct.ThrowIfCancellationRequested();
                throw new IOException(
                    LocalizationService.Instance.IsIndonesian
                        ? $"Rclone transfer gagal (kode {proc.ExitCode}): {errorTail}"
                        : $"Rclone transfer failed (code {proc.ExitCode}): {errorTail}");
            }
        }
        finally
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        }
    }

    private static string ExtractMd5FromElement(JsonElement el)
    {
        if (el.TryGetProperty("Hashes", out var hashesEl) && hashesEl.ValueKind == JsonValueKind.Object)
        {
            if (hashesEl.TryGetProperty("md5", out var md5El))
                return (md5El.GetString() ?? string.Empty).ToLowerInvariant();
            if (hashesEl.TryGetProperty("MD5", out var md5UpperEl))
                return (md5UpperEl.GetString() ?? string.Empty).ToLowerInvariant();
        }
        return string.Empty;
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunProcessCaptureAsync(
        string fileName,
        IReadOnlyList<string> args,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();

            using var reg = ct.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            });

            Task<string> outTask = proc.StandardOutput.ReadToEndAsync(ct);
            Task<string> errTask = proc.StandardError.ReadToEndAsync(ct);
            await Task.WhenAll(outTask, errTask, proc.WaitForExitAsync(ct)).ConfigureAwait(false);

            return (proc.ExitCode, await outTask, await errTask);
        }
        finally
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        }
    }
}
