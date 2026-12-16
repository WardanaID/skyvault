using System.Net;
using System.Text.Json;
using SkyVault.Core.Localization;

namespace SkyVault.Core.Services;

public sealed partial class DriveResumableUploadEngine
{
    private Task<HttpResponseMessage> SendDriveApiInstanceAsync(
        Func<string, HttpRequestMessage> requestFactory,
        Func<bool, CancellationToken, Task<string>> accessTokenProvider,
        Action<string>? onRetryNotice,
        CancellationToken ct,
        bool throwOnFinalFailure = true,
        string? fileName = null,
        string operationLabel = "DriveAPI")
    {
        return SendDriveApiCoreAsync(
            _httpClient,
            _delayAsync,
            requestFactory,
            accessTokenProvider,
            onRetryNotice,
            ct,
            throwOnFinalFailure,
            fileName,
            operationLabel);
    }

    internal static Task<HttpResponseMessage> SendDriveApiWithRetryAsync(
        Func<string, HttpRequestMessage> requestFactory,
        Func<bool, CancellationToken, Task<string>> accessTokenProvider,
        Action<string>? onRetryNotice,
        CancellationToken ct,
        bool throwOnFinalFailure = true,
        string? fileName = null,
        string operationLabel = "DriveAPI")
    {
        return SendDriveApiCoreAsync(
            StreamingHttp,
            static (ms, token) => Task.Delay(ms, token),
            requestFactory,
            accessTokenProvider,
            onRetryNotice,
            ct,
            throwOnFinalFailure,
            fileName,
            operationLabel);
    }

    private static async Task<HttpResponseMessage> SendDriveApiCoreAsync(
        HttpClient httpClient,
        Func<int, CancellationToken, Task> delayAsync,
        Func<string, HttpRequestMessage> requestFactory,
        Func<bool, CancellationToken, Task<string>> accessTokenProvider,
        Action<string>? onRetryNotice,
        CancellationToken ct,
        bool throwOnFinalFailure = true,
        string? fileName = null,
        string operationLabel = "DriveAPI")
    {
        const int MaxAttempts = 35;
        bool forceRefresh = false;
        HttpResponseMessage? lastResp = null;

        for (int attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            string token = await accessTokenProvider(forceRefresh, ct).ConfigureAwait(false);
            forceRefresh = false;

            using var req = requestFactory(token);
            var resp = await httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

            if (resp.IsSuccessStatusCode)
            {
                return resp;
            }

            if (resp.StatusCode == HttpStatusCode.Unauthorized && attempt < MaxAttempts)
            {
                resp.Dispose();
                forceRefresh = true;
                onRetryNotice?.Invoke(LocalizationService.Instance["EngineRefreshingToken"]);
                AppDiagnosticsLogger.LogRetry("DriveAPI", $"HTTP 401 pada {operationLabel}, memperbarui token ({attempt}/{MaxAttempts})", fileName);
                continue;
            }

            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            bool isQuota = IsRateLimitResponse(resp.StatusCode, body);

            if ((isQuota || IsTransientServerError(resp.StatusCode)) && attempt < MaxAttempts)
            {
                int status = (int)resp.StatusCode;
                resp.Dispose();
                int delayMs = ComputeQuotaAwareBackoffMs(attempt, isQuota);
                onRetryNotice?.Invoke(LocalizationService.Instance.Format("EngineWaitingQuotaSlotFormat", attempt, MaxAttempts));
                if (attempt == 1 || attempt % 5 == 0)
                {
                    AppDiagnosticsLogger.LogRetry(
                        "DriveAPI",
                        $"HTTP {status} pada {operationLabel}, tunggu {delayMs}ms (percobaan {attempt}/{MaxAttempts})",
                        fileName,
                        attempt == 1 ? body : "(Sama: HTTP 403 rateLimitExceeded)");
                }
                await delayAsync(delayMs, ct).ConfigureAwait(false);
                continue;
            }

            if (!throwOnFinalFailure)
            {
                return resp;
            }

            lastResp = resp;
            int finalStatus = (int)resp.StatusCode;
            string concise = FormatFriendlyDriveError($"Permintaan Google Drive gagal ({operationLabel})", finalStatus, body);
            string fullDiag = $"Operation: {operationLabel} (Attempt={attempt}/{MaxAttempts})\nHTTP Status: {finalStatus} ({resp.ReasonPhrase})\nResponse Body:\n{body}";
            lastResp.Dispose();

            AppDiagnosticsLogger.LogError("DriveAPI", concise, fileName, fullDiag);
            throw new DriveUploadException(concise, finalStatus, fullDiag);
        }

        return lastResp ?? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
    }

    private static bool IsRateLimitResponse(HttpStatusCode code, string body)
    {
        int status = (int)code;
        if (status == 429) return true;
        if (status == 403 &&
            (body.Contains("rateLimitExceeded", StringComparison.OrdinalIgnoreCase) ||
             body.Contains("userRateLimitExceeded", StringComparison.OrdinalIgnoreCase) ||
             body.Contains("RATE_LIMIT_EXCEEDED", StringComparison.OrdinalIgnoreCase) ||
             body.Contains("Queries per minute", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        return false;
    }

    private static bool IsTransientServerError(HttpStatusCode code)
    {
        int status = (int)code;
        return status is 500 or 502 or 503 or 504;
    }

    private static int ComputeQuotaAwareBackoffMs(int attempt, bool isQuotaLimit)
    {
        if (!isQuotaLimit)
        {
            int netBase = attempt switch
            {
                1 => 500,
                2 => 1000,
                3 => 2000,
                4 => 3500,
                _ => 5000
            };
            return netBase + Random.Shared.Next(50, 250);
        }

        // Agile slot-catching jitter (0.65s - 2.1s) so SkyVault grabs refilling global quota slots right away!
        int quotaBase = attempt switch
        {
            1 => 650,
            2 => 950,
            3 => 1250,
            4 => 1500,
            _ => 1650
        };
        return quotaBase + Random.Shared.Next(120, 650);
    }

    public static string FormatFriendlyDriveError(string prefix, int httpStatusCode, string rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
        {
            return $"{prefix} (HTTP {httpStatusCode})";
        }

        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            if (doc.RootElement.TryGetProperty("error", out var errObj) && errObj.ValueKind == JsonValueKind.Object)
            {
                string message = errObj.TryGetProperty("message", out var mEl) ? mEl.GetString() ?? "" : "";
                string reason = string.Empty;

                if (errObj.TryGetProperty("errors", out var errsArr) &&
                    errsArr.ValueKind == JsonValueKind.Array &&
                    errsArr.GetArrayLength() > 0 &&
                    errsArr[0].TryGetProperty("reason", out var rEl))
                {
                    reason = rEl.GetString() ?? string.Empty;
                }

                if (!string.IsNullOrWhiteSpace(message))
                {
                    string reasonTag = string.IsNullOrWhiteSpace(reason) ? "" : $" [{reason}]";
                    return $"{prefix} (HTTP {httpStatusCode}{reasonTag}): {message}";
                }
            }
        }
        catch
        {
        }

        string clean = rawBody.Replace("\r", " ").Replace("\n", " ").Trim();
        return clean.Length > 320
            ? $"{prefix} (HTTP {httpStatusCode}): {clean[..320]}..."
            : $"{prefix} (HTTP {httpStatusCode}): {clean}";
    }
}
