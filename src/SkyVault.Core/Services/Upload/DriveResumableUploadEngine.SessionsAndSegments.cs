using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using SkyVault.Core.Localization;
using SkyVault.Core.Models;

namespace SkyVault.Core.Services;

public sealed partial class DriveResumableUploadEngine
{
    private async Task<string> InitiateResumableSessionAsync(
        string fileName,
        string mimeType,
        string parentFolderId,
        long totalBytes,
        DateTime? captureTimeLocal,
        Dictionary<string, string>? initialPublicProperties,
        Func<bool, CancellationToken, Task<string>> accessTokenProvider,
        Action<string>? onRetryNote,
        CancellationToken ct)
    {
        const string endpoint = "https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&fields=id,name,size,md5Checksum,webViewLink";
        string bodyJson = BuildCreateFileMetadataJson(fileName, parentFolderId, captureTimeLocal, initialPublicProperties);

        using var resp = await SendDriveApiInstanceAsync(
            token =>
            {
                var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = new StringContent(bodyJson, Encoding.UTF8, "application/json")
                };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                req.Headers.Add("X-Upload-Content-Type", mimeType);
                req.Headers.Add("X-Upload-Content-Length", totalBytes.ToString(CultureInfo.InvariantCulture));
                return req;
            },
            accessTokenProvider,
            onRetryNote,
            ct,
            fileName: fileName,
            operationLabel: "InitResumableSession").ConfigureAwait(false);

        return resp.Headers.Location?.ToString()
               ?? throw new IOException("Server Google Drive tidak mengembalikan URI sesi Resumable Upload.");
    }

    private async Task<(long? CommittedOffset, JsonElement CompletedJson)> TryQuerySessionStateAsync(
        string sessionUri,
        long totalBytes,
        Func<bool, CancellationToken, Task<string>> accessTokenProvider,
        CancellationToken ct)
    {
        try
        {
            string token = await accessTokenProvider(false, ct).ConfigureAwait(false);
            using var content = new ByteArrayContent([]);
            content.Headers.ContentLength = 0;
            content.Headers.TryAddWithoutValidation("Content-Range", $"bytes */{totalBytes}");

            using var req = new HttpRequestMessage(HttpMethod.Put, sessionUri) { Content = content };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            int code = (int)resp.StatusCode;
            if (code == 308)
            {
                if (resp.Headers.TryGetValues("Range", out var values))
                {
                    var range = values.FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(range) && range.Contains('-'))
                    {
                        var lastPart = range[(range.IndexOf('-') + 1)..];
                        if (long.TryParse(lastPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var upperInclusive))
                        {
                            return (upperInclusive + 1, default);
                        }
                    }
                }
                return (0, default);
            }

            if (resp.IsSuccessStatusCode)
            {
                string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                JsonElement cloned = string.IsNullOrWhiteSpace(json)
                    ? default
                    : JsonDocument.Parse(json).RootElement.Clone();
                return (totalBytes, cloned);
            }

            return (null, default);
        }
        catch
        {
            return (null, default);
        }
    }

    private readonly record struct SegmentUploadOutcome(bool IsCompleted, long NextOffset, JsonElement CompletedMetadata);

    private async Task<SegmentUploadOutcome> SendResumableSegmentWithRetryAsync(
        FileStream fileStream,
        string fileName,
        string sessionUri,
        long initialSegmentStart,
        long initialSegmentLength,
        long segmentEndInclusive,
        long totalFileBytes,
        bool isFinalCommitTail,
        Func<bool, CancellationToken, Task<string>> accessTokenProvider,
        Func<long> bandwidthLimitBytesProvider,
        Action<long> onBytesStreamedFromInitialStart,
        Action<string> onRetryNotice,
        CancellationToken ct)
    {
        // High-agility slot-catching retry: 45 attempts with 0.8s-2.2s randomized jitter (~75s total)
        // catches refilling Google token-bucket slots immediately instead of sleeping 8.3s past open slots!
        const int MaxAttempts = 45;
        bool forceTokenRefresh = false;
        bool needsSessionOffsetQuery = false;
        long activeStart = initialSegmentStart;

        for (int attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            if (needsSessionOffsetQuery)
            {
                needsSessionOffsetQuery = false;
                var (committedOffset, alreadyCompletedJson) = await TryQuerySessionStateAsync(sessionUri, totalFileBytes, accessTokenProvider, ct).ConfigureAwait(false);
                if (alreadyCompletedJson.ValueKind == JsonValueKind.Object)
                {
                    AppDiagnosticsLogger.LogInfo("Upload", $"Server Google Drive mengonfirmasi file sudah terkomit penuh pada pemeriksaan ulang percobaan {attempt}.", fileName);
                    return new SegmentUploadOutcome(true, totalFileBytes, alreadyCompletedJson);
                }
                if (committedOffset.HasValue && committedOffset.Value > activeStart && committedOffset.Value <= segmentEndInclusive + 1)
                {
                    if (committedOffset.Value > segmentEndInclusive && !isFinalCommitTail)
                    {
                        return new SegmentUploadOutcome(false, committedOffset.Value, default);
                    }
                    if (committedOffset.Value <= segmentEndInclusive)
                    {
                        activeStart = committedOffset.Value;
                    }
                }
            }

            long activeLength = (segmentEndInclusive - activeStart) + 1;
            long alreadyCommittedInThisSegment = activeStart - initialSegmentStart;

            string token = await accessTokenProvider(forceTokenRefresh, ct).ConfigureAwait(false);
            forceTokenRefresh = false;

            fileStream.Position = activeStart;
            using var slice = new SubRangeFileStream(fileStream, activeStart, activeLength);
            using var throttled = new ThrottledReadStream(slice, bandwidthLimitBytesProvider, leaveOpen: true);
            using var liveStream = new LiveSocketProgressStream(
                throttled,
                forwarded => onBytesStreamedFromInitialStart(alreadyCommittedInThisSegment + forwarded));
            using var content = new StreamContent(liveStream, SocketFrameBytes);
            content.Headers.ContentLength = activeLength;
            content.Headers.ContentRange = new ContentRangeHeaderValue(activeStart, segmentEndInclusive, totalFileBytes);

            using var putReq = new HttpRequestMessage(HttpMethod.Put, sessionUri)
            {
                Content = content
            };
            putReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            try
            {
                using var resp = await _httpClient.SendAsync(putReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                int statusCode = (int)resp.StatusCode;

                if (statusCode == 308)
                {
                    long nextOffset = segmentEndInclusive + 1;
                    if (resp.Headers.TryGetValues("Range", out var values))
                    {
                        var range = values.FirstOrDefault();
                        if (!string.IsNullOrWhiteSpace(range) && range.Contains('-'))
                        {
                            var upperStr = range[(range.IndexOf('-') + 1)..];
                            if (long.TryParse(upperStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var upper))
                            {
                                nextOffset = upper + 1;
                            }
                        }
                    }
                    return new SegmentUploadOutcome(false, nextOffset, default);
                }

                if (resp.IsSuccessStatusCode)
                {
                    string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    JsonElement cloned = string.IsNullOrWhiteSpace(json)
                        ? default
                        : JsonDocument.Parse(json).RootElement.Clone();
                    return new SegmentUploadOutcome(true, totalFileBytes, cloned);
                }

                if (resp.StatusCode == HttpStatusCode.Unauthorized && attempt < MaxAttempts)
                {
                    forceTokenRefresh = true;
                    onRetryNotice(LocalizationService.Instance["EngineRefreshingToken"]);
                    AppDiagnosticsLogger.LogRetry("Upload", $"HTTP 401 pada PUT segmen, memperbarui token OAuth (percobaan {attempt}/{MaxAttempts})", fileName);
                    continue;
                }

                string errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                bool isQuotaLimit = IsRateLimitResponse(resp.StatusCode, errBody);

                if ((isQuotaLimit || IsTransientServerError(resp.StatusCode)) && attempt < MaxAttempts)
                {
                    // Only query session offset after 5xx server errors (not after 403 rateLimitExceeded, which rejected before touching bytes!)
                    if (!isQuotaLimit)
                    {
                        needsSessionOffsetQuery = true;
                    }

                    int delayMs = ComputeQuotaAwareBackoffMs(attempt, isQuotaLimit);
                    string note = isFinalCommitTail
                        ? LocalizationService.Instance.Format("EngineCommitBusyRetryFormat", attempt, MaxAttempts)
                        : LocalizationService.Instance.Format("EngineApiBusyRetryFormat", attempt, MaxAttempts);

                    // Log every 1st, 5th, 10th... quota retry to avoid flooding disk I/O with identical JSON blocks
                    if (attempt == 1 || attempt % 5 == 0)
                    {
                        AppDiagnosticsLogger.LogRetry(
                            "Upload",
                            $"HTTP {statusCode} saat {(isFinalCommitTail ? "komit akhir" : "streaming segmen")} ({UnifiedFootageItem.FormatBytes(activeLength)}), tunggu {delayMs}ms (percobaan {attempt}/{MaxAttempts})",
                            fileName,
                            attempt == 1 ? errBody : "(Sama: HTTP 403 rateLimitExceeded pada kuota bersama project_number:202264815644)");
                    }

                    onRetryNotice(note);
                    await _delayAsync(delayMs, ct).ConfigureAwait(false);
                    continue;
                }

                string concise = FormatFriendlyDriveError("Google Drive upload gagal", statusCode, errBody);
                string fullDiag = $"Operation: ResumableSegmentPUT (FinalTail={isFinalCommitTail}, Bytes={activeStart}-{segmentEndInclusive}/{totalFileBytes}, Attempt={attempt}/{MaxAttempts})\nHTTP Status: {statusCode} ({resp.ReasonPhrase})\nResponse Body:\n{errBody}";
                AppDiagnosticsLogger.LogError("Upload", concise, fileName, fullDiag);
                throw new DriveUploadException(concise, statusCode, fullDiag);
            }
            catch (HttpRequestException httpEx) when (attempt < MaxAttempts && !ct.IsCancellationRequested)
            {
                needsSessionOffsetQuery = true;
                int delayMs = ComputeQuotaAwareBackoffMs(attempt, isQuotaLimit: false);
                AppDiagnosticsLogger.LogRetry(
                    "Upload",
                    $"Gangguan jaringan sementara ({httpEx.Message}), mencoba ulang ({attempt}/{MaxAttempts}) setelah {delayMs}ms",
                    fileName,
                    httpEx.ToString());
                onRetryNotice(LocalizationService.Instance.Format("EngineNetReconnectRetryFormat", attempt, MaxAttempts));
                await _delayAsync(delayMs, ct).ConfigureAwait(false);
            }
        }

        string exhaustedMsg = LocalizationService.Instance["EngineQuotaExhaustedError"];
        AppDiagnosticsLogger.LogError("Upload", exhaustedMsg, fileName);
        throw new DriveUploadException(exhaustedMsg, 429, exhaustedMsg);
    }
}
