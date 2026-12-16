using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public sealed partial class DriveResumableUploadEngine
{
    public async Task<(bool Succeeded, int WrittenChunkCount)> UpdateFileLabelPropertiesAsync(
        string driveFileId,
        bool isFavorite,
        IReadOnlyList<string> tags,
        DateTime updatedUtc,
        int previousCloudTagChunks,
        Func<bool, CancellationToken, Task<string>> accessTokenProvider,
        string? fileName = null,
        CancellationToken ct = default)
    {
        if (!CloudStreamService.IsRealGoogleDriveFileId(driveFileId))
        {
            return (false, previousCloudTagChunks);
        }

        var (props, writtenChunks) = FootageLabelEngine.EncodeDrivePropertiesPatch(
            isFavorite,
            tags,
            updatedUtc,
            previousCloudTagChunks);

        string bodyJson = JsonSerializer.Serialize(new { properties = props });
        string url = $"https://www.googleapis.com/drive/v3/files/{Uri.EscapeDataString(driveFileId)}?fields=id,properties";

        using var resp = await SendDriveApiInstanceAsync(
            token => new HttpRequestMessage(HttpMethod.Patch, url)
            {
                Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
                Content = new StringContent(bodyJson, Encoding.UTF8, "application/json")
            },
            accessTokenProvider,
            null,
            ct,
            throwOnFinalFailure: false,
            fileName: fileName,
            operationLabel: "UpdateLabelProperties").ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode)
        {
            string err = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            AppDiagnosticsLogger.LogWarning(
                "Labels",
                $"Gagal sinkronisasi favorit/tag ke Google Drive (HTTP {(int)resp.StatusCode})",
                fileName ?? driveFileId,
                err);
            return (false, previousCloudTagChunks);
        }

        return (true, writtenChunks);
    }

    /// <summary>
    /// Fast cross-device pull: fetches only Drive files carrying SkyVault's public <c>sv_lbl=1</c> marker
    /// in a single paginated Drive API v3 query, reconciles them against local SQLite by timestamp,
    /// and flushes any locally newer / pending edits back up to Google Drive.
    /// </summary>
    public async Task<bool> PullAccountCloudLabelsDirectAsync(
        string accountId,
        Func<bool, CancellationToken, Task<string>> accessTokenProvider,
        CancellationToken ct = default)
    {
        var remoteLabels = new List<CloudFileLabelMetadata>();
        string q = Uri.EscapeDataString(FootageLabelEngine.DriveLabeledFilesQuery);
        string fields = Uri.EscapeDataString("nextPageToken,files(id,name,size,md5Checksum,properties)");
        string? pageToken = null;

        do
        {
            ct.ThrowIfCancellationRequested();
            string url = $"https://www.googleapis.com/drive/v3/files?q={q}&fields={fields}&pageSize=1000" +
                         (string.IsNullOrEmpty(pageToken) ? string.Empty : $"&pageToken={Uri.EscapeDataString(pageToken)}");

            using var resp = await SendDriveApiInstanceAsync(
                token => new HttpRequestMessage(HttpMethod.Get, url)
                {
                    Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
                },
                accessTokenProvider,
                null,
                ct,
                throwOnFinalFailure: false,
                operationLabel: "PullCloudLabels").ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                break;
            }

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);

            if (doc.RootElement.TryGetProperty("files", out var filesArr) && filesArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in filesArr.EnumerateArray())
                {
                    string id = f.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? string.Empty : string.Empty;
                    if (string.IsNullOrWhiteSpace(id)) continue;

                    string name = f.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
                    long size = f.TryGetProperty("size", out var sEl) && long.TryParse(sEl.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sv)
                        ? sv
                        : 0;
                    string md5 = f.TryGetProperty("md5Checksum", out var mEl) ? (mEl.GetString() ?? string.Empty).ToLowerInvariant() : string.Empty;

                    remoteLabels.Add(FootageLabelEngine.ParseCloudFileLabelMetadata(f, id, accountId, name, size, md5));
                }
            }

            pageToken = doc.RootElement.TryGetProperty("nextPageToken", out var npEl) ? npEl.GetString() : null;
        } while (!string.IsNullOrWhiteSpace(pageToken));

        bool anyLocalChange = await _database.ReconcileCloudLabelsBatchAsync(remoteLabels).ConfigureAwait(false);
        await PushPendingLabelsForAccountDirectAsync(accountId, accessTokenProvider, ct).ConfigureAwait(false);
        return anyLocalChange;
    }

    public async Task<int> PushPendingLabelsForAccountDirectAsync(
        string accountId,
        Func<bool, CancellationToken, Task<string>> accessTokenProvider,
        CancellationToken ct = default)
    {
        var pendingList = await _database.GetPendingCloudLabelPushesAsync(accountId).ConfigureAwait(false);
        if (pendingList.Count == 0) return 0;

        int pushedCount = 0;
        foreach (var push in pendingList)
        {
            ct.ThrowIfCancellationRequested();
            var (ok, writtenChunks) = await UpdateFileLabelPropertiesAsync(
                push.DriveFileId,
                push.IsFavorite,
                push.Tags,
                push.UpdatedUtc,
                push.PreviousCloudTagChunks,
                accessTokenProvider,
                push.FileName,
                ct).ConfigureAwait(false);

            if (ok)
            {
                await _database.MarkFootageLabelCloudSyncedAsync(push.ItemId, push.UpdatedUtc, writtenChunks).ConfigureAwait(false);
                pushedCount++;
            }
        }

        return pushedCount;
    }

    public static string BuildCreateFileMetadataJson(
        string fileName,
        string parentFolderId,
        DateTime? captureTimeLocal,
        Dictionary<string, string>? initialPublicProperties = null)
    {
        var payload = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["name"] = fileName,
            ["parents"] = new[] { parentFolderId }
        };

        if (captureTimeLocal.HasValue && FootageTimestampResolver.IsPlausibleCaptureTime(captureTimeLocal.Value))
        {
            var (rfc3339Utc, appPropUtc, appPropLocal) = FootageTimestampResolver.FormatDriveCaptureMetadata(captureTimeLocal.Value);
            payload["createdTime"] = rfc3339Utc;
            payload["modifiedTime"] = rfc3339Utc;
            payload["appProperties"] = new Dictionary<string, string>
            {
                [FootageTimestampResolver.AppPropCaptureUtcKey] = appPropUtc,
                [FootageTimestampResolver.AppPropCaptureLocalKey] = appPropLocal
            };
        }

        if (initialPublicProperties is { Count: > 0 })
        {
            payload["properties"] = initialPublicProperties;
        }

        return JsonSerializer.Serialize(payload);
    }

    private async Task<(string Md5, string? WebViewLink)?> FetchFileMetadataByIdAsync(
        string fileId,
        string? fileName,
        Func<bool, CancellationToken, Task<string>> accessTokenProvider,
        CancellationToken ct)
    {
        string url = $"https://www.googleapis.com/drive/v3/files/{Uri.EscapeDataString(fileId)}?fields=md5Checksum,webViewLink";
        using var resp = await SendDriveApiInstanceAsync(
            token => new HttpRequestMessage(HttpMethod.Get, url)
            {
                Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
            },
            accessTokenProvider,
            null,
            ct,
            throwOnFinalFailure: false,
            fileName: fileName,
            operationLabel: "VerifyFileMd5").ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode) return null;
        string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        string md5 = doc.RootElement.TryGetProperty("md5Checksum", out var m) ? (m.GetString() ?? "").ToLowerInvariant() : "";
        string? web = doc.RootElement.TryGetProperty("webViewLink", out var w) ? w.GetString() : null;
        return (md5, web);
    }

    /// <summary>
    /// Single-request multipart upload for small .SRT telemetry sidecar files (cuts API calls in half vs 2-step resumable).
    /// </summary>
    private async Task<bool> TryUploadSmallSidecarMultipartAsync(
        string sidecarPath,
        string parentFolderId,
        DateTime? captureTimeLocal,
        Func<bool, CancellationToken, Task<string>> accessTokenProvider,
        CancellationToken ct)
    {
        try
        {
            string fileName = Path.GetFileName(sidecarPath);
            byte[] fileBytes = await File.ReadAllBytesAsync(sidecarPath, ct).ConfigureAwait(false);
            string metaJson = BuildCreateFileMetadataJson(fileName, parentFolderId, captureTimeLocal);

            const string uploadUrl = "https://www.googleapis.com/upload/drive/v3/files?uploadType=multipart&fields=id";

            using var resp = await SendDriveApiInstanceAsync(
                token =>
                {
                    string boundary = $"skyvault_{Guid.NewGuid():N}";
                    var multipart = new MultipartContent("related", boundary);

                    var jsonPart = new StringContent(metaJson, Encoding.UTF8, "application/json");
                    multipart.Add(jsonPart);

                    var binPart = new ByteArrayContent(fileBytes);
                    binPart.Headers.ContentType = new MediaTypeHeaderValue("application/x-subrip");
                    multipart.Add(binPart);

                    var req = new HttpRequestMessage(HttpMethod.Post, uploadUrl) { Content = multipart };
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    return req;
                },
                accessTokenProvider,
                null,
                ct,
                throwOnFinalFailure: false,
                fileName: fileName,
                operationLabel: "UploadSidecarSrt").ConfigureAwait(false);

            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.LogWarning("Upload", $"Gagal mengunggah sidecar .SRT opsional: {ex.Message}", Path.GetFileName(sidecarPath), ex.ToString());
            return false;
        }
    }
}
