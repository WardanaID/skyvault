using System.Globalization;
using System.Text.RegularExpressions;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public sealed partial class DroneMediaScanner
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov"
    };

    private static readonly HashSet<string> PhotoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg"
    };

    private static readonly HashSet<string> RawExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dng"
    };

    private static readonly HashSet<string> ProxyVideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".lrf", ".lrv"
    };

    private static readonly HashSet<string> IgnoredDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "$RECYCLE.BIN", "System Volume Information", ".Trash", ".Spotlight-V100", "FOUND.000",
        "SteamLibrary", "SteamApps", "Android", "LOST.DIR", "Windows", "Program Files",
        "Program Files (x86)", "ProgramData", "AppData", "node_modules", ".git", ".vs",
        "AUXF", "MISC", "Alarms", "Audiobooks", "Notifications", "Podcasts", "Ringtones", "Music"
    };

    [GeneratedRegex(@"(?:DJI_|PTSC_|ATOM_|VID_|IMG_|GX|GOPR)?(?<dt>20\d{2}[01]\d[0-3]\d[_-]?\d{6})", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex DroneTimestampRegex();

    public List<RemovableDriveSummary> GetDetectedRemovableDrives()
    {
        var results = new List<RemovableDriveSummary>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady || drive.DriveType != DriveType.Removable)
                {
                    continue;
                }

                string root = drive.RootDirectory.FullName;
                bool isDroneCard = HasDroneFolderStructure(root);

                results.Add(new RemovableDriveSummary
                {
                    DriveRoot = root,
                    VolumeLabel = SafeGet(() => drive.VolumeLabel, "SD_CARD"),
                    FileSystem = SafeGet(() => drive.DriveFormat, "exFAT"),
                    VolumeSerial = $"{root.TrimEnd('\\')}_{drive.TotalSize}",
                    TotalBytes = drive.TotalSize,
                    FreeBytes = drive.AvailableFreeSpace,
                    UsedBytes = Math.Max(0, drive.TotalSize - drive.AvailableFreeSpace),
                    IsDroneCard = isDroneCard
                });
            }
            catch
            {
                // Ignore drives transitioning state
            }
        }
        return results;
    }

    public Task<List<ScannedLocalFootage>> ScanDirectoryAsync(
        string rootPath,
        string? volumeId = null,
        bool isRemovableDrive = false,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var discovered = new List<ScannedLocalFootage>();
            if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
            {
                return discovered;
            }

            string normalizedRoot = Path.GetFullPath(rootPath);
            string effectiveVolumeId = !string.IsNullOrWhiteSpace(volumeId)
                ? volumeId
                : normalizedRoot.ToUpperInvariant();

            // Pre-index any AUXF sidecar directories (Potensic ATOM stores .LRV proxies and .THM JPEG thumbnails in AUXF)
            var auxProxyByBase = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
            var auxThumbByBase = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);

            var directoriesToVisit = new Queue<string>();

            if (isRemovableDrive)
            {
                // If removable card has dedicated drone folders (ATOM_001, DCIM, DJI_*, AUTEL_*),
                // target them directly to avoid crawling unrelated folders on multi-purpose SD cards!
                var droneRoots = FindDedicatedDroneFoldersOnCard(normalizedRoot);
                if (droneRoots.Count > 0)
                {
                    foreach (var dr in droneRoots)
                    {
                        IndexAuxfFolderIfPresent(dr, auxProxyByBase, auxThumbByBase);
                        directoriesToVisit.Enqueue(dr);
                    }
                }
                else
                {
                    IndexAuxfFolderIfPresent(normalizedRoot, auxProxyByBase, auxThumbByBase);
                    directoriesToVisit.Enqueue(normalizedRoot);
                }
            }
            else
            {
                IndexAuxfFolderIfPresent(normalizedRoot, auxProxyByBase, auxThumbByBase);
                directoriesToVisit.Enqueue(normalizedRoot);
            }

            while (directoriesToVisit.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var currentDir = directoriesToVisit.Dequeue();

                IndexAuxfFolderIfPresent(currentDir, auxProxyByBase, auxThumbByBase);

                string[] files;
                try
                {
                    foreach (var subDir in Directory.EnumerateDirectories(currentDir))
                    {
                        var dirName = Path.GetFileName(subDir);
                        if (!IgnoredDirectoryNames.Contains(dirName) && !dirName.StartsWith('.'))
                        {
                            directoriesToVisit.Enqueue(subDir);
                        }
                    }

                    files = Directory.GetFiles(currentDir);
                }
                catch
                {
                    continue;
                }

                if (files.Length == 0)
                {
                    continue;
                }

                var srtByBase = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
                var localProxyByBase = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
                var localThumbByBase = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
                var primaryFiles = new List<(FileInfo Info, FootageMediaType MediaType, string BaseName)>();

                foreach (var filePath in files)
                {
                    var ext = Path.GetExtension(filePath);
                    if (string.IsNullOrEmpty(ext)) continue;

                    var baseName = Path.GetFileNameWithoutExtension(filePath);
                    var fi = new FileInfo(filePath);
                    if (!fi.Exists || fi.Length <= 0) continue;

                    if (ext.Equals(".srt", StringComparison.OrdinalIgnoreCase))
                    {
                        srtByBase[baseName] = fi;
                    }
                    else if (ProxyVideoExtensions.Contains(ext))
                    {
                        localProxyByBase[baseName] = fi;
                    }
                    else if (ext.Equals(".thm", StringComparison.OrdinalIgnoreCase))
                    {
                        localThumbByBase[baseName] = fi;
                    }
                    else if (VideoExtensions.Contains(ext))
                    {
                        primaryFiles.Add((fi, FootageMediaType.Video, baseName));
                    }
                    else if (RawExtensions.Contains(ext))
                    {
                        primaryFiles.Add((fi, FootageMediaType.RawPhoto, baseName));
                    }
                    else if (PhotoExtensions.Contains(ext))
                    {
                        primaryFiles.Add((fi, FootageMediaType.Photo, baseName));
                    }
                }

                foreach (var (info, mediaType, baseName) in primaryFiles)
                {
                    string relativePath = Path.GetRelativePath(normalizedRoot, info.FullName)
                        .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);

                    FileInfo? srt = mediaType == FootageMediaType.Video && srtByBase.TryGetValue(baseName, out var s) ? s : null;

                    FileInfo? proxy = null;
                    if (mediaType == FootageMediaType.Video)
                    {
                        if (!localProxyByBase.TryGetValue(baseName, out proxy))
                        {
                            auxProxyByBase.TryGetValue(baseName, out proxy);
                        }
                    }

                    FileInfo? thm = null;
                    if (!localThumbByBase.TryGetValue(baseName, out thm))
                    {
                        auxThumbByBase.TryGetValue(baseName, out thm);
                    }

                    discovered.Add(new ScannedLocalFootage
                    {
                        PrimaryFilePath = info.FullName,
                        FileName = info.Name,
                        BaseName = baseName,
                        SourceRoot = normalizedRoot,
                        VolumeId = effectiveVolumeId,
                        RelativePath = relativePath,
                        IsRemovableDrive = isRemovableDrive,
                        MediaType = mediaType,
                        SizeBytes = info.Length,
                        LastWriteUtcTicks = info.LastWriteUtcTicksSafe(),
                        CaptureTimeLocal = ExtractCaptureTimeLocal(info),
                        CompanionSrtPath = srt?.FullName,
                        CompanionSrtBytes = srt?.Length ?? 0,
                        CompanionProxyPath = proxy?.FullName,
                        CompanionProxyBytes = proxy?.Length ?? 0,
                        CompanionThumbPath = thm?.FullName,
                        CompanionThumbBytes = thm?.Length ?? 0
                    });
                }
            }

            return discovered;
        }, cancellationToken);
    }

    private static bool HasDroneFolderStructure(string rootPath)
    {
        return FindDedicatedDroneFoldersOnCard(rootPath).Count > 0;
    }

    private static List<string> FindDedicatedDroneFoldersOnCard(string rootPath)
    {
        var matches = new List<string>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(rootPath))
            {
                string name = Path.GetFileName(dir);
                if (name.Equals("DCIM", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("ATOM_", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("DJI_", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("AUTEL", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("PRIVATE", StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(dir);
                }
            }
        }
        catch
        {
            // Ignore inaccessible directories
        }
        return matches;
    }

    private static void IndexAuxfFolderIfPresent(
        string parentDir,
        Dictionary<string, FileInfo> auxProxyByBase,
        Dictionary<string, FileInfo> auxThumbByBase)
    {
        try
        {
            string auxDir = Path.Combine(parentDir, "AUXF");
            if (!Directory.Exists(auxDir)) return;

            foreach (var file in Directory.EnumerateFiles(auxDir))
            {
                var ext = Path.GetExtension(file);
                var baseName = Path.GetFileNameWithoutExtension(file);
                if (ProxyVideoExtensions.Contains(ext))
                {
                    auxProxyByBase[baseName] = new FileInfo(file);
                }
                else if (ext.Equals(".thm", StringComparison.OrdinalIgnoreCase))
                {
                    auxThumbByBase[baseName] = new FileInfo(file);
                }
            }
        }
        catch
        {
            // Non-fatal
        }
    }

    public static DateTime ExtractCaptureTimeLocal(FileInfo fileInfo)
    {
        var match = DroneTimestampRegex().Match(fileInfo.Name);
        if (match.Success)
        {
            var raw = match.Groups["dt"].Value.Replace("_", "").Replace("-", "");
            if (DateTime.TryParseExact(
                    raw,
                    "yyyyMMddHHmmss",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeLocal,
                    out var parsed))
            {
                return parsed;
            }
        }

        var writeTime = fileInfo.LastWriteTime;
        var createTime = fileInfo.CreationTime;
        return (createTime > new DateTime(2010, 1, 1) && createTime < writeTime) ? createTime : writeTime;
    }

    private static string SafeGet(Func<string> getter, string fallback)
    {
        try
        {
            var val = getter();
            return string.IsNullOrWhiteSpace(val) ? fallback : val;
        }
        catch
        {
            return fallback;
        }
    }
}

internal static class FileInfoExtensions
{
    public static long LastWriteUtcTicksSafe(this FileInfo fi)
    {
        try { return fi.LastWriteTimeUtc.Ticks; }
        catch { return 0; }
    }
}
