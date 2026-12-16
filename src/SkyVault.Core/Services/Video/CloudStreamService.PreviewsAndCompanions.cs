using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public sealed partial class CloudStreamService
{
    [GeneratedRegex(@"=s\d+", RegexOptions.Compiled)]
    private static partial Regex ThumbSizeSuffixRegex();

    public async Task<string?> TryFetchAndCacheCloudThumbnailAsync(
        GoogleAccountProfile account,
        string driveFileId,
        string destinationJpgPath,
        CancellationToken ct = default)
    {
        if (!IsRealGoogleDriveFileId(driveFileId)) return null;
        if (File.Exists(destinationJpgPath) && new FileInfo(destinationJpgPath).Length > 256)
        {
            return destinationJpgPath;
        }

        try
        {
            string metaUrl = $"https://www.googleapis.com/drive/v3/files/{Uri.EscapeDataString(driveFileId)}?fields=thumbnailLink";
            using var metaResp = await DriveResumableUploadEngine.SendDriveApiWithRetryAsync(
                token => new HttpRequestMessage(HttpMethod.Get, metaUrl)
                {
                    Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
                },
                (force, tokenCt) => GetAccessTokenAsync(account, force, tokenCt),
                null,
                ct,
                throwOnFinalFailure: false,
                operationLabel: "GetThumbnailLink").ConfigureAwait(false);

            if (!metaResp.IsSuccessStatusCode) return null;

            string json = await metaResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("thumbnailLink", out var tlEl) || string.IsNullOrWhiteSpace(tlEl.GetString()))
            {
                return null;
            }

            // Upgrade Google's default =s220 thumbnail URL to crisp =s520 widescreen resolution
            string thumbUrl = ThumbSizeSuffixRegex().Replace(tlEl.GetString()!, "=s520");
            string token = await GetAccessTokenAsync(account, false, ct).ConfigureAwait(false);

            using var imgReq = new HttpRequestMessage(HttpMethod.Get, thumbUrl);
            imgReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var imgResp = await MediaHttp.SendAsync(imgReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!imgResp.IsSuccessStatusCode)
            {
                // Some lh3.googleusercontent.com signed URLs reject Bearer headers and work directly without Authorization
                using var signedReq = new HttpRequestMessage(HttpMethod.Get, thumbUrl);
                using var signedResp = await MediaHttp.SendAsync(signedReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!signedResp.IsSuccessStatusCode) return null;

                byte[] signedBytes = await signedResp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                if (signedBytes.Length <= 256) return null;
                Directory.CreateDirectory(Path.GetDirectoryName(destinationJpgPath)!);
                await File.WriteAllBytesAsync(destinationJpgPath, signedBytes, ct).ConfigureAwait(false);
                return destinationJpgPath;
            }

            byte[] bytes = await imgResp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (bytes.Length <= 256) return null;

            Directory.CreateDirectory(Path.GetDirectoryName(destinationJpgPath)!);
            await File.WriteAllBytesAsync(destinationJpgPath, bytes, ct).ConfigureAwait(false);
            return destinationJpgPath;
        }
        catch
        {
            return null;
        }
    }

    public async Task<string?> TryDownloadCloudPhotoAsync(
        GoogleAccountProfile account,
        string driveFileId,
        string fileName,
        CancellationToken ct = default)
    {
        if (!IsRealGoogleDriveFileId(driveFileId)) return null;
        string ext = Path.GetExtension(fileName);
        if (string.IsNullOrWhiteSpace(ext)) ext = ".jpg";
        string cachedPath = Path.Combine(_cloudPreviewCacheDir, $"{driveFileId}{ext}");
        if (File.Exists(cachedPath) && new FileInfo(cachedPath).Length > 0)
        {
            return cachedPath;
        }

        try
        {
            string url = $"https://www.googleapis.com/drive/v3/files/{Uri.EscapeDataString(driveFileId)}?alt=media";
            using var resp = await DriveResumableUploadEngine.SendDriveApiWithRetryAsync(
                token => new HttpRequestMessage(HttpMethod.Get, url)
                {
                    Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
                },
                (force, tokenCt) => GetAccessTokenAsync(account, force, tokenCt),
                null,
                ct,
                throwOnFinalFailure: false,
                fileName: fileName,
                operationLabel: "DownloadCloudPhoto").ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode) return null;
            byte[] data = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (data.Length == 0) return null;

            await File.WriteAllBytesAsync(cachedPath, data, ct).ConfigureAwait(false);
            return cachedPath;
        }
        catch
        {
            return null;
        }
    }

    public string? TryGetCachedCompanionSrtPath(string? driveVideoFileId)
    {
        if (!IsRealGoogleDriveFileId(driveVideoFileId)) return null;
        string cachedSrt = Path.Combine(_cloudPreviewCacheDir, $"{driveVideoFileId}.srt");
        return File.Exists(cachedSrt) && new FileInfo(cachedSrt).Length > 0 ? cachedSrt : null;
    }

    public async Task<string?> TryFetchCompanionSrtAsync(
        GoogleAccountProfile account,
        string driveVideoFileId,
        string baseName,
        CancellationToken ct = default)
    {
        if (!IsRealGoogleDriveFileId(driveVideoFileId)) return null;
        string cachedSrt = Path.Combine(_cloudPreviewCacheDir, $"{driveVideoFileId}.srt");
        if (File.Exists(cachedSrt) && new FileInfo(cachedSrt).Length > 0)
        {
            return cachedSrt;
        }

        try
        {
            // Look up parent folder of the video file, then find sibling <baseName>.SRT
            string parentUrl = $"https://www.googleapis.com/drive/v3/files/{Uri.EscapeDataString(driveVideoFileId)}?fields=parents";
            using var parentResp = await DriveResumableUploadEngine.SendDriveApiWithRetryAsync(
                token => new HttpRequestMessage(HttpMethod.Get, parentUrl)
                {
                    Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
                },
                (force, tokenCt) => GetAccessTokenAsync(account, force, tokenCt),
                null,
                ct,
                throwOnFinalFailure: false,
                operationLabel: "GetVideoParentForSrt").ConfigureAwait(false);

            if (!parentResp.IsSuccessStatusCode) return null;
            string parentJson = await parentResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var parentDoc = JsonDocument.Parse(parentJson);
            if (!parentDoc.RootElement.TryGetProperty("parents", out var pArr) ||
                pArr.ValueKind != JsonValueKind.Array ||
                pArr.GetArrayLength() == 0)
            {
                return null;
            }

            string parentId = pArr[0].GetString() ?? "";
            if (string.IsNullOrWhiteSpace(parentId)) return null;

            string escapedBase = baseName.Replace("\\", "\\\\").Replace("'", "\\'");
            string q = Uri.EscapeDataString($"'{parentId}' in parents and (name = '{escapedBase}.SRT' or name = '{escapedBase}.srt') and trashed = false");
            string listUrl = $"https://www.googleapis.com/drive/v3/files?q={q}&fields=files(id)&pageSize=1";

            using var listResp = await DriveResumableUploadEngine.SendDriveApiWithRetryAsync(
                token => new HttpRequestMessage(HttpMethod.Get, listUrl)
                {
                    Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
                },
                (force, tokenCt) => GetAccessTokenAsync(account, force, tokenCt),
                null,
                ct,
                throwOnFinalFailure: false,
                operationLabel: "FindCloudSrt").ConfigureAwait(false);

            if (!listResp.IsSuccessStatusCode) return null;
            string listJson = await listResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var listDoc = JsonDocument.Parse(listJson);
            if (!listDoc.RootElement.TryGetProperty("files", out var filesArr) ||
                filesArr.ValueKind != JsonValueKind.Array ||
                filesArr.GetArrayLength() == 0)
            {
                return null;
            }

            string srtId = filesArr[0].GetProperty("id").GetString() ?? "";
            if (string.IsNullOrWhiteSpace(srtId)) return null;

            string dlUrl = $"https://www.googleapis.com/drive/v3/files/{Uri.EscapeDataString(srtId)}?alt=media";
            using var dlResp = await DriveResumableUploadEngine.SendDriveApiWithRetryAsync(
                token => new HttpRequestMessage(HttpMethod.Get, dlUrl)
                {
                    Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
                },
                (force, tokenCt) => GetAccessTokenAsync(account, force, tokenCt),
                null,
                ct,
                throwOnFinalFailure: false,
                operationLabel: "DownloadCloudSrt").ConfigureAwait(false);

            if (!dlResp.IsSuccessStatusCode) return null;
            byte[] srtBytes = await dlResp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (srtBytes.Length == 0) return null;

            await File.WriteAllBytesAsync(cachedSrt, srtBytes, ct).ConfigureAwait(false);
            return cachedSrt;
        }
        catch
        {
            return null;
        }
    }

    public async Task<(string ProxyFileId, long SizeBytes, string FileName)?> TryFindCompanionProxyFileAsync(
        GoogleAccountProfile account,
        string driveVideoFileId,
        string baseName,
        CancellationToken ct = default)
    {
        if (!IsRealGoogleDriveFileId(driveVideoFileId)) return null;

        try
        {
            string parentUrl = $"https://www.googleapis.com/drive/v3/files/{Uri.EscapeDataString(driveVideoFileId)}?fields=parents";
            using var parentResp = await DriveResumableUploadEngine.SendDriveApiWithRetryAsync(
                token => new HttpRequestMessage(HttpMethod.Get, parentUrl)
                {
                    Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
                },
                (force, tokenCt) => GetAccessTokenAsync(account, force, tokenCt),
                null,
                ct,
                throwOnFinalFailure: false,
                operationLabel: "GetVideoParentForProxy").ConfigureAwait(false);

            if (!parentResp.IsSuccessStatusCode) return null;
            string parentJson = await parentResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var parentDoc = JsonDocument.Parse(parentJson);
            if (!parentDoc.RootElement.TryGetProperty("parents", out var pArr) ||
                pArr.ValueKind != JsonValueKind.Array ||
                pArr.GetArrayLength() == 0)
            {
                return null;
            }

            string parentId = pArr[0].GetString() ?? "";
            if (string.IsNullOrWhiteSpace(parentId)) return null;

            string escapedBase = baseName.Replace("\\", "\\\\").Replace("'", "\\'");
            string q = Uri.EscapeDataString(
                $"'{parentId}' in parents and (name = '{escapedBase}.LRV' or name = '{escapedBase}.lrv' or name = '{escapedBase}.LRF' or name = '{escapedBase}.lrf') and trashed = false");
            string listUrl = $"https://www.googleapis.com/drive/v3/files?q={q}&fields=files(id,name,size)&pageSize=1";

            using var listResp = await DriveResumableUploadEngine.SendDriveApiWithRetryAsync(
                token => new HttpRequestMessage(HttpMethod.Get, listUrl)
                {
                    Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
                },
                (force, tokenCt) => GetAccessTokenAsync(account, force, tokenCt),
                null,
                ct,
                throwOnFinalFailure: false,
                operationLabel: "FindCloudProxy").ConfigureAwait(false);

            if (!listResp.IsSuccessStatusCode) return null;
            string listJson = await listResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var listDoc = JsonDocument.Parse(listJson);
            if (!listDoc.RootElement.TryGetProperty("files", out var filesArr) ||
                filesArr.ValueKind != JsonValueKind.Array ||
                filesArr.GetArrayLength() == 0)
            {
                return null;
            }

            var f0 = filesArr[0];
            string proxyId = f0.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
            string proxyName = f0.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
            long proxySize = f0.TryGetProperty("size", out var sEl) && long.TryParse(sEl.GetString(), out var sv) ? sv : 0;

            if (string.IsNullOrWhiteSpace(proxyId) || proxySize <= 0) return null;
            return (proxyId, proxySize, proxyName);
        }
        catch
        {
            return null;
        }
    }
}
