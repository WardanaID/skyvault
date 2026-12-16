using System.Net;
using System.Text.Json;
using SkyVault.Core.Localization;

namespace SkyVault.Core.Services;

public sealed partial class AppUpdateService
{
    public async Task<AppUpdateCheckResult> CheckForUpdatesAsync(
        Version? currentVersionOverride = null,
        CancellationToken ct = default)
    {
        Version currentVer = currentVersionOverride ?? GetCurrentVersion();
        string currentStr = $"{currentVer.Major}.{currentVer.Minor}.{currentVer.Build}";
        string apiUrl = $"https://api.github.com/repos/{_repoOwner}/{_repoName}/releases/latest";
        string webReleasesUrl = $"https://github.com/{_repoOwner}/{_repoName}/releases";

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
            req.Headers.TryAddWithoutValidation("User-Agent", $"SkyVault-Desktop/{currentStr}");
            req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");

            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                return new AppUpdateCheckResult(
                    false,
                    currentStr,
                    currentStr,
                    string.Empty,
                    string.Empty,
                    webReleasesUrl,
                    null,
                    null,
                    0,
                    null,
                    null,
                    null,
                    LocalizationService.Instance.Format("UpdateNoPublicReleaseFormat", currentStr));
            }

            if (!resp.IsSuccessStatusCode)
            {
                return new AppUpdateCheckResult(
                    false,
                    currentStr,
                    currentStr,
                    string.Empty,
                    string.Empty,
                    webReleasesUrl,
                    null,
                    null,
                    0,
                    null,
                    null,
                    null,
                    LocalizationService.Instance.Format("UpdateCheckHttpErrorFormat", (int)resp.StatusCode));
            }

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParseGitHubLatestReleaseJson(json, currentVer);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.LogWarning("AutoUpdate", $"Gagal memeriksa pembaruan aplikasi: {ex.Message}");
            return new AppUpdateCheckResult(
                false,
                currentStr,
                currentStr,
                string.Empty,
                string.Empty,
                webReleasesUrl,
                null,
                null,
                0,
                null,
                null,
                null,
                LocalizationService.Instance.Format("UpdateCheckNetworkErrorFormat", ex.Message));
        }
    }

    public static AppUpdateCheckResult ParseGitHubLatestReleaseJson(string json, Version currentVer)
    {
        string currentStr = $"{currentVer.Major}.{currentVer.Minor}.{currentVer.Build}";
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string tagName = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "" : "";
        string title = root.TryGetProperty("name", out var nameEl) && !string.IsNullOrWhiteSpace(nameEl.GetString())
            ? nameEl.GetString()!
            : tagName;
        string body = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? "" : "";
        string htmlUrl = root.TryGetProperty("html_url", out var urlEl) ? urlEl.GetString() ?? "" : "";
        DateTime? publishedUtc = root.TryGetProperty("published_at", out var pubEl) && DateTimeOffset.TryParse(pubEl.GetString(), out var dto)
            ? dto.UtcDateTime
            : null;

        string? installerUrl = null;
        string? installerName = null;
        long installerSize = 0;
        string? portableUrl = null;
        string? checksumsUrl = null;

        if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsEl.EnumerateArray())
            {
                string aName = asset.TryGetProperty("name", out var an) ? an.GetString() ?? "" : "";
                string dlUrl = asset.TryGetProperty("browser_download_url", out var bdu) ? bdu.GetString() ?? "" : "";
                long aSize = asset.TryGetProperty("size", out var szEl) && szEl.TryGetInt64(out var sv) ? sv : 0;

                if (string.IsNullOrWhiteSpace(aName) || string.IsNullOrWhiteSpace(dlUrl)) continue;

                if (aName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                    (installerUrl is null || aName.Contains("Setup", StringComparison.OrdinalIgnoreCase)))
                {
                    installerUrl = dlUrl;
                    installerName = aName;
                    installerSize = aSize;
                }
                else if (aName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && portableUrl is null)
                {
                    portableUrl = dlUrl;
                }
                else if (aName.Contains("SHA256", StringComparison.OrdinalIgnoreCase))
                {
                    checksumsUrl = dlUrl;
                }
            }
        }

        if (!TryParseSemanticVersion(tagName, out Version latestVer))
        {
            return new AppUpdateCheckResult(
                false,
                currentStr,
                currentStr,
                title,
                body,
                htmlUrl,
                installerUrl,
                installerName,
                installerSize,
                portableUrl,
                checksumsUrl,
                publishedUtc,
                LocalizationService.Instance.Format("UpdateAlreadyLatestFormat", currentStr));
        }

        string latestStr = $"{latestVer.Major}.{latestVer.Minor}.{latestVer.Build}";
        bool hasNewer = latestVer > currentVer;

        string status = hasNewer
            ? LocalizationService.Instance.Format("UpdateNewerAvailableFormat", latestStr, currentStr)
            : LocalizationService.Instance.Format("UpdateAlreadyLatestFormat", currentStr);

        return new AppUpdateCheckResult(
            hasNewer,
            currentStr,
            latestStr,
            title,
            body,
            htmlUrl,
            installerUrl,
            installerName,
            installerSize,
            portableUrl,
            checksumsUrl,
            publishedUtc,
            status);
    }
}
