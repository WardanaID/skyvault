using System.Globalization;
using Dapper;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.Core.Data;

public sealed partial class SkyVaultDatabase
{
    public async Task<List<WatchedFolderRecord>> GetWatchedFoldersAsync()
    {
        await using var conn = OpenConnection();
        var rows = await conn.QueryAsync<(string FolderPath, string DisplayName, string AddedUtc)>(
            "SELECT FolderPath, DisplayName, AddedUtc FROM watched_folders ORDER BY AddedUtc DESC");
        return rows.Select(r => new WatchedFolderRecord
        {
            FolderPath = r.FolderPath,
            DisplayName = r.DisplayName,
            AddedUtc = DateTime.TryParse(r.AddedUtc, out var dt) ? dt : DateTime.UtcNow
        }).ToList();
    }

    public async Task AddWatchedFolderAsync(string folderPath)
    {
        var full = Path.GetFullPath(folderPath);
        var name = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(name)) name = full;

        await using var conn = OpenConnection();
        await conn.ExecuteAsync(
            """
            INSERT INTO watched_folders (FolderPath, DisplayName, AddedUtc)
            VALUES (@FolderPath, @DisplayName, @AddedUtc)
            ON CONFLICT(FolderPath) DO NOTHING
            """,
            new { FolderPath = full, DisplayName = name, AddedUtc = DateTime.UtcNow.ToString("O") });
    }

    public async Task RemoveWatchedFolderAsync(string folderPath)
    {
        await using var conn = OpenConnection();
        await conn.ExecuteAsync("DELETE FROM watched_folders WHERE FolderPath = @FolderPath", new { FolderPath = folderPath });
    }

    public async Task<AppSettingsModel> LoadSettingsAsync()
    {
        await using var conn = OpenConnection();
        var rows = await conn.QueryAsync<(string SettingKey, string SettingValue)>("SELECT SettingKey, SettingValue FROM app_settings");
        var map = rows.ToDictionary(x => x.SettingKey, x => x.SettingValue, StringComparer.OrdinalIgnoreCase);

        var model = new AppSettingsModel();
        if (map.TryGetValue(nameof(model.LanguageCode), out var lang)) model.LanguageCode = lang;
        if (map.TryGetValue(nameof(model.ThemeMode), out var theme)) model.ThemeMode = theme;
        if (map.TryGetValue(nameof(model.StagingFolderPath), out var stg) && !string.IsNullOrWhiteSpace(stg)) model.StagingFolderPath = stg;
        if (map.TryGetValue(nameof(model.AutoCleanStaging), out var ac) && bool.TryParse(ac, out var acb)) model.AutoCleanStaging = acb;
        if (map.TryGetValue(nameof(model.BandwidthLimitKbps), out var bw) && long.TryParse(bw, out var bwl)) model.BandwidthLimitKbps = bwl;
        if (map.TryGetValue(nameof(model.SyncProxyFiles), out var sp) && bool.TryParse(sp, out var spb)) model.SyncProxyFiles = spb;
        if (map.TryGetValue(nameof(model.MinimizeToTray), out var mt) && bool.TryParse(mt, out var mtb)) model.MinimizeToTray = mtb;
        // Live server verification before deletion is mandatory and cannot be disabled via persisted settings
        model.VerifyLiveBeforeDelete = true;
        if (map.TryGetValue(nameof(model.DefaultSessionLabel), out var sl)) model.DefaultSessionLabel = sl;
        if (map.TryGetValue(nameof(model.CloudStreamQuality), out var csq) && Enum.TryParse<CloudStreamQuality>(csq, ignoreCase: true, out var parsedQ))
        {
            model.CloudStreamQuality = parsedQ;
        }
        if (map.TryGetValue(nameof(model.AutoCheckUpdates), out var acu) && bool.TryParse(acu, out var acub))
        {
            model.AutoCheckUpdates = acub;
        }
        if (map.TryGetValue(nameof(model.LastSeenAppVersion), out var lastSeenVer))
        {
            model.LastSeenAppVersion = lastSeenVer;
        }
        if (map.TryGetValue(nameof(model.UiScalePercent), out var uiScaleRaw) && int.TryParse(uiScaleRaw, out var uiScaleParsed))
        {
            model.UiScalePercent = UiScalingPolicy.NormalizeUiScalePercent(uiScaleParsed);
        }
        if (map.TryGetValue(nameof(model.TextScalePercent), out var textScaleRaw) && int.TryParse(textScaleRaw, out var textScaleParsed))
        {
            model.TextScalePercent = UiScalingPolicy.NormalizeTextScalePercent(textScaleParsed);
        }
        return model;
    }

    public async Task SaveSettingsAsync(AppSettingsModel settings)
    {
        await using var conn = OpenConnection();
        await using var tx = await conn.BeginTransactionAsync();

        var pairs = new Dictionary<string, string>
        {
            [nameof(settings.LanguageCode)] = settings.LanguageCode,
            [nameof(settings.ThemeMode)] = settings.ThemeMode,
            [nameof(settings.StagingFolderPath)] = settings.StagingFolderPath,
            [nameof(settings.AutoCleanStaging)] = settings.AutoCleanStaging.ToString(),
            [nameof(settings.BandwidthLimitKbps)] = settings.BandwidthLimitKbps.ToString(),
            [nameof(settings.SyncProxyFiles)] = settings.SyncProxyFiles.ToString(),
            [nameof(settings.MinimizeToTray)] = settings.MinimizeToTray.ToString(),
            [nameof(settings.VerifyLiveBeforeDelete)] = bool.TrueString,
            [nameof(settings.DefaultSessionLabel)] = settings.DefaultSessionLabel ?? string.Empty,
            [nameof(settings.CloudStreamQuality)] = settings.CloudStreamQuality.ToString(),
            [nameof(settings.AutoCheckUpdates)] = settings.AutoCheckUpdates.ToString(),
            [nameof(settings.LastSeenAppVersion)] = settings.LastSeenAppVersion ?? string.Empty,
            [nameof(settings.UiScalePercent)] = UiScalingPolicy.NormalizeUiScalePercent(settings.UiScalePercent).ToString(CultureInfo.InvariantCulture),
            [nameof(settings.TextScalePercent)] = UiScalingPolicy.NormalizeTextScalePercent(settings.TextScalePercent).ToString(CultureInfo.InvariantCulture)
        };

        foreach (var kv in pairs)
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO app_settings (SettingKey, SettingValue)
                VALUES (@Key, @Val)
                ON CONFLICT(SettingKey) DO UPDATE SET SettingValue = excluded.SettingValue
                """,
                new { Key = kv.Key, Val = kv.Value },
                tx);
        }

        await tx.CommitAsync();
    }
}
