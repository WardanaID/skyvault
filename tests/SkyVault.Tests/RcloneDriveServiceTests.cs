using SkyVault.Core.Services;
using Xunit;

namespace SkyVault.Tests;

public sealed class RcloneDriveServiceTests
{
    [Fact]
    public void ExtractTokenJsonFromAuthorizeOutput_ParsesMultiLinePasteBlock()
    {
        const string sampleOutput = """
            2026/11/28 20:38:00 NOTICE: Make sure your Redirect URL is set to "http://127.0.0.1:53682/"
            Paste the following into your remote machine --->
            {"access_token":"ya29.a0AfH6SM_TEST","token_type":"Bearer","refresh_token":"1//0g_TEST","expiry":"2026-11-28T21:38:00.1234567+07:00"}
            <---End paste
            """;

        string? tokenJson = RcloneDriveService.ExtractTokenJsonFromAuthorizeOutput(sampleOutput);
        Assert.NotNull(tokenJson);
        Assert.Contains("ya29.a0AfH6SM_TEST", tokenJson);
        Assert.Contains("refresh_token", tokenJson);
    }

    [Fact]
    public void ParseLsJsonRecords_ExtractsMd5PairsCompanionSrtAndBuildsDriveWebLink()
    {
        const string lsJson = """
            [
              {
                "Path": "2026/2026-11-28 - Pantai Melasti/PTSC_1569.MP4",
                "Name": "PTSC_1569.MP4",
                "Size": 171802469,
                "MimeType": "video/mp4",
                "ModTime": "2026-11-28T16:42:10Z",
                "IsDir": false,
                "Hashes": { "md5": "9F86D081884C7D659A2FEAA0C55AD015" },
                "ID": "1AbCdEfGhIjKlMnOpQrStUv"
              },
              {
                "Path": "2026/2026-11-28 - Pantai Melasti/PTSC_1569.SRT",
                "Name": "PTSC_1569.SRT",
                "Size": 6519,
                "MimeType": "application/x-subrip",
                "ModTime": "2026-11-28T16:42:10Z",
                "IsDir": false,
                "Hashes": { "md5": "11223344556677889900aabbccddeeff" },
                "ID": "1SrtFileId12345"
              }
            ]
            """;

        var records = RcloneDriveService.ParseLsJsonRecords(
            lsJson,
            "sv_12345",
            "warda@gmail.com",
            "SkyVault Drone Footage");

        var clip = Assert.Single(records);
        Assert.Equal("1AbCdEfGhIjKlMnOpQrStUv", clip.DriveFileId);
        Assert.Equal("9f86d081884c7d659a2feaa0c55ad015", clip.Md5Checksum);
        Assert.Equal(171802469, clip.SizeBytes);
        Assert.Equal("SkyVault Drone Footage/2026/2026-11-28 - Pantai Melasti", clip.RelativeFolderPath);
        Assert.True(clip.HasCompanionSrt);
        Assert.Equal("https://drive.google.com/file/d/1AbCdEfGhIjKlMnOpQrStUv/view", clip.WebViewLink);
    }

    [Fact]
    public void TryParseRcloneStatsJsonLine_ExtractsBytesAndThroughput()
    {
        const string logLine = """{"level":"info","msg":"Transferred: 45 MiB / 160 MiB","stats":{"bytes":47185920,"speed":12582912.5,"totalBytes":167772160}}""";

        bool ok = RcloneDriveService.TryParseRcloneStatsJsonLine(logLine, out long sent, out double speed);
        Assert.True(ok);
        Assert.Equal(47185920, sent);
        Assert.Equal(12582912.5, speed, 1);
    }

    [Fact]
    public void TryParseRcloneStatsJsonLine_ReadsTransferringArraySpeed_WhenTopLevelSpeedIsZero()
    {
        // Exact JSON shape emitted by rclone v1.76 during initial upload warmup (top-level speed is 0, transferring[0].speed has real speed!)
        const string warmupJson = """{"time":"2026-11-28T21:06:59+07:00","level":"info","stats":{"bytes":1044480,"elapsedTime":0.1978,"speed":0,"totalBytes":2097152,"transferring":[{"bytes":1044480,"name":"PTSC_1569.MP4","percentage":49,"size":2097152,"speed":5349257.64,"speedAvg":0}]}}""";

        bool ok = RcloneDriveService.TryParseRcloneStatsJsonLine(warmupJson, out long sent, out double speed, out _);
        Assert.True(ok);
        Assert.Equal(1044480, sent);
        Assert.Equal(5349257.64, speed, 2);
    }

    [Fact]
    public void TryParseRcloneStatsJsonLine_ExtractsEtaAndPrefersActiveTransferringBytes()
    {
        const string jsonWithEta = """{"level":"info","stats":{"bytes":16777216,"eta":24,"speed":8388608,"transferring":[{"bytes":12582912,"eta":18,"name":"PTSC_1961.MP4","percentage":4,"size":327046793,"speed":9437184.5}]}}""";

        bool ok = RcloneDriveService.TryParseRcloneStatsJsonLine(jsonWithEta, out long sent, out double speed, out double? eta);
        Assert.True(ok);
        Assert.Equal(12582912, sent);
        Assert.Equal(9437184.5, speed, 1);
        Assert.Equal(18, eta);
    }

    [Fact]
    public async Task UpdateUploadJobStateByIdAsync_UpdatesProgressWithoutMutatingBoundObservableObject()
    {
        string tempDb = Path.Combine(Path.GetTempPath(), $"skyvault_test_{Guid.NewGuid():N}.db");
        try
        {
            var db = new SkyVault.Core.Data.SkyVaultDatabase(tempDb);
            await db.InitializeAsync();

            var job = new SkyVault.Core.Models.UploadJobRecord
            {
                JobId = "job_thread_safe_01",
                FileName = "PTSC_1961.MP4",
                SourcePath = @"F:\ATOM_001\DCIM\PTSC_1961.MP4",
                SizeBytes = 327046793,
                Status = SkyVault.Core.Models.FootageSyncStatus.Queued
            };
            await db.UpsertUploadJobAsync(job);

            int propertyChangedFires = 0;
            job.PropertyChanged += (_, _) => Interlocked.Increment(ref propertyChangedFires);

            await db.UpdateUploadJobStateByIdAsync(
                job.JobId,
                327046793,
                167772160,
                "abcd1234abcd1234abcd1234abcd1234",
                "https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&upload_id=test",
                SkyVault.Core.Models.FootageSyncStatus.Uploading,
                null);

            Assert.Equal(0, propertyChangedFires);

            var loaded = Assert.Single(await db.GetUploadJobsAsync());
            Assert.Equal(167772160, loaded.BytesSent);
            Assert.Equal("abcd1234abcd1234abcd1234abcd1234", loaded.Md5Checksum);
            Assert.Equal(SkyVault.Core.Models.FootageSyncStatus.Uploading, loaded.Status);
        }
        finally
        {
            try { if (File.Exists(tempDb)) File.Delete(tempDb); } catch { }
        }
    }

    [Fact]
    public void ComputeNextSegmentPlan_ReservesTiny256KbTailForFinalCommit_Preventing90PercentRollback()
    {
        // Exact size of user's PTSC_1956.MP4 (260,514,062 bytes = ~248.4 MB)
        const long totalSize = 260_514_062L;
        long pos = 0;
        var segments = new List<(long Start, long Length, bool IsFinal)>();

        while (pos < totalSize)
        {
            var (len, isFinal) = DriveResumableUploadEngine.ComputeNextSegmentPlan(pos, totalSize);
            segments.Add((pos, len, isFinal));
            if (!isFinal)
            {
                // Every non-final segment MUST be an exact multiple of 256 KB (262,144 bytes) per Google Scotty spec!
                Assert.Equal(0, len % DriveResumableUploadEngine.ResumableBlockUnitBytes);
            }
            pos += len;
        }

        Assert.Equal(totalSize, pos);
        Assert.Equal(5, segments.Count);
        Assert.All(segments.Take(4), s => Assert.False(s.IsFinal));

        var finalTail = segments.Last();
        Assert.True(finalTail.IsFinal);
        Assert.InRange(finalTail.Length, 1, DriveResumableUploadEngine.ResumableBlockUnitBytes);
        Assert.Equal(205_070L, finalTail.Length); // Only 200 KB sent during final Files.Commit!
    }

    [Fact]
    public void FormatFriendlyDriveError_And_DiagnosticsLogger_PreserveFullUntruncatedJson()
    {
        const string sample403Json = """
            {
              "error": {
                "code": 403,
                "message": "Quota exceeded for quota metric 'Queries' and limit 'Previous quota: Requests per minute' of service 'drive.googleapis.com' for consumer 'project_number:202264815644'.",
                "errors": [
                  {
                    "message": "Quota exceeded",
                    "domain": "usageLimits",
                    "reason": "rateLimitExceeded"
                  }
                ]
              }
            }
            """;

        string friendly = DriveResumableUploadEngine.FormatFriendlyDriveError("Google Drive upload gagal", 403, sample403Json);
        Assert.Contains("HTTP 403 [rateLimitExceeded]", friendly);
        Assert.Contains("Quota exceeded for quota metric 'Queries'", friendly);

        string tempLog = Path.Combine(Path.GetTempPath(), $"skyvault_diag_{Guid.NewGuid():N}.log");
        try
        {
            AppDiagnosticsLogger.ConfigureCustomLogPath(tempLog);
            AppDiagnosticsLogger.ClearInMemory();
            AppDiagnosticsLogger.LogError("Upload", friendly, "PTSC_1956.MP4", sample403Json);

            string report = AppDiagnosticsLogger.BuildCopyableReport(errorsAndRetriesOnly: true, filterFileName: "PTSC_1956.MP4");
            Assert.Contains("PTSC_1956.MP4", report);
            Assert.Contains("project_number:202264815644", report);
            Assert.Contains("rateLimitExceeded", report);
            Assert.True(File.Exists(tempLog));
        }
        finally
        {
            try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
        }
    }

    [Fact]
    public async Task MergeAndUpsertAccountAsync_MigratesExistingRcloneCloudFilesToCustomOAuthWithoutZeroReset()
    {
        string tempDb = Path.Combine(Path.GetTempPath(), $"skyvault_merge_{Guid.NewGuid():N}.db");
        try
        {
            var db = new SkyVault.Core.Data.SkyVaultDatabase(tempDb);
            await db.InitializeAsync();

            var rcloneAcc = new SkyVault.Core.Models.GoogleAccountProfile
            {
                AccountId = "sv_05901115638144873360",
                Email = "agungwardana@ubb.ac.id",
                DisplayName = "Agung Wardana",
                AuthProvider = "Rclone",
                RootFolderId = "1DGeVFKjske7luhp7uPmcK1kAgknpjTsF",
                RootFolderName = "SkyVault Drone Footage",
                IndexedClipCount = 1,
                IsActiveUploadTarget = true
            };
            await db.UpsertAccountAsync(rcloneAcc);

            await db.UpsertCloudFileAsync(new SkyVault.Core.Models.CloudFileRecord
            {
                DriveFileId = "1pDwjJkyDDB89zBm_LuozvIERT2tR-b-s",
                AccountId = "sv_05901115638144873360",
                AccountEmail = "agungwardana@ubb.ac.id",
                Name = "PTSC_1963.MP4",
                RelativeFolderPath = "SkyVault Drone Footage/2026/2026-11-21",
                SizeBytes = 133345663,
                Md5Checksum = "f6dfd3bde7afe5344ef8f10f9234ccee",
                CaptureTimeUtc = DateTime.UtcNow
            });

            var customOAuthAcc = new SkyVault.Core.Models.GoogleAccountProfile
            {
                AccountId = "05901115638144873360",
                Email = "agungwardana@ubb.ac.id",
                DisplayName = "Agung Wardana",
                AuthProvider = "CustomOAuth",
                RootFolderId = "1DGeVFKjske7luhp7uPmcK1kAgknpjTsF",
                RootFolderName = "SkyVault Drone Footage",
                IndexedClipCount = 1,
                IsActiveUploadTarget = true
            };

            await db.MergeAndUpsertAccountAsync("sv_05901115638144873360", customOAuthAcc);

            var accounts = await db.GetAccountsAsync();
            var singleAcc = Assert.Single(accounts);
            Assert.Equal("05901115638144873360", singleAcc.AccountId);
            Assert.Equal("CustomOAuth", singleAcc.AuthProvider);
            Assert.True(singleAcc.IsActiveUploadTarget);

            var cloudFiles = await db.GetActiveCloudFilesAsync();
            var singleClip = Assert.Single(cloudFiles);
            Assert.Equal("05901115638144873360", singleClip.AccountId);
            Assert.Equal("PTSC_1963.MP4", singleClip.Name);

            // Verify orphan job rebind heals stale sv_ TargetAccountId by matching email
            await db.UpsertUploadJobAsync(new SkyVault.Core.Models.UploadJobRecord
            {
                JobId = "orphan_job_1920",
                FileName = "PTSC_1920.MP4",
                SourcePath = @"F:\ATOM_001\DCIM\PTSC_1920.MP4",
                SizeBytes = 585384326,
                TargetAccountId = "sv_05901115638144873360",
                TargetAccountEmail = "agungwardana@ubb.ac.id",
                Status = SkyVault.Core.Models.FootageSyncStatus.Error
            });

            await db.RebindOrphanJobsToActiveAccountsAsync();
            var reboundJob = Assert.Single(await db.GetUploadJobsAsync());
            Assert.Equal("05901115638144873360", reboundJob.TargetAccountId);

            // Verify EffectiveThumbnailPath switches cleanly during hover preview and resets to base thumbnail
            var item = new SkyVault.Core.Models.UnifiedFootageItem { ThumbnailPath = @"C:\Thumbs\poster.jpg" };
            Assert.Equal(@"C:\Thumbs\poster.jpg", item.EffectiveThumbnailPath);
            item.ActiveHoverFramePath = @"C:\Hover\f2.jpg";
            Assert.Equal(@"C:\Hover\f2.jpg", item.EffectiveThumbnailPath);
            item.ActiveHoverFramePath = null;
            Assert.Equal(@"C:\Thumbs\poster.jpg", item.EffectiveThumbnailPath);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { if (File.Exists(tempDb)) File.Delete(tempDb); } catch { }
        }
    }

    [Fact]
    public async Task ParseUserAboutJson_UsesIndividualDriveUsageForWorkspacePool_AndComputesRemainingForPersonalGmail()
    {
        SkyVault.Core.Localization.LocalizationService.Instance.LanguageCode = "id-ID";

        // 1. Google Workspace for Education Pooled Storage (100 TB org pool, 22.45 TB org used, 217.34 GB personal Drive used)
        const string workspaceAboutJson = """
            {
              "user": {
                "permissionId": "05901115638144873360",
                "emailAddress": "agungwardana@ubb.ac.id",
                "displayName": "Agung Wardana"
              },
              "storageQuota": {
                "limit": "109951162777600",
                "usage": "24684036043571",
                "usageInDrive": "233367044915",
                "usageInDriveTrash": "0"
              }
            }
            """;

        var (_, wsEmail, _, wsUsed, wsTotal) = DriveResumableUploadEngine.ParseUserAboutJson(workspaceAboutJson);
        Assert.Equal("agungwardana@ubb.ac.id", wsEmail);
        Assert.Equal(233_367_044_915L, wsUsed);
        Assert.Equal(0L, wsTotal);

        var wsProfile = new SkyVault.Core.Models.GoogleAccountProfile
        {
            AccountId = "sv_05901115638144873360",
            Email = wsEmail,
            QuotaUsedBytes = wsUsed,
            QuotaTotalBytes = wsTotal
        };
        Assert.False(wsProfile.HasQuotaLimit);
        Assert.Contains("217", wsProfile.FormattedQuotaSummary);
        Assert.Contains("GB digunakan", wsProfile.FormattedQuotaSummary);
        Assert.DoesNotContain("100", wsProfile.FormattedQuotaSummary);
        Assert.DoesNotContain("TB", wsProfile.FormattedQuotaSummary);

        // 2. Personal Consumer Gmail (15 GB limit, 5 GB used -> 10 GB remaining)
        const string gmailAboutJson = """
            {
              "user": {
                "permissionId": "9988776655",
                "emailAddress": "warda@gmail.com",
                "displayName": "Warda"
              },
              "storageQuota": {
                "limit": "16106127360",
                "usage": "5368709120",
                "usageInDrive": "4294967296",
                "usageInDriveTrash": "0"
              }
            }
            """;

        var (_, gmEmail, _, gmUsed, gmTotal) = DriveResumableUploadEngine.ParseUserAboutJson(gmailAboutJson);
        var gmProfile = new SkyVault.Core.Models.GoogleAccountProfile
        {
            AccountId = "sv_9988776655",
            Email = gmEmail,
            QuotaUsedBytes = gmUsed,
            QuotaTotalBytes = gmTotal
        };
        Assert.True(gmProfile.HasQuotaLimit);
        Assert.Equal(10_737_418_240L, gmProfile.QuotaFreeBytes);
        Assert.Contains("Sisa", gmProfile.FormattedQuotaSummary);

        // 3. Stale 100 TB row in SQLite for Workspace email is normalized on GetAccountsAsync()
        string tempDb = Path.Combine(Path.GetTempPath(), $"skyvault_quota_{Guid.NewGuid():N}.db");
        try
        {
            var db = new SkyVault.Core.Data.SkyVaultDatabase(tempDb);
            await db.InitializeAsync();
            await db.UpsertAccountAsync(new SkyVault.Core.Models.GoogleAccountProfile
            {
                AccountId = "sv_ubb",
                Email = "agungwardana@ubb.ac.id",
                DisplayName = "Agung Wardana",
                AuthProvider = "Rclone",
                QuotaUsedBytes = 233_367_044_915L,
                QuotaTotalBytes = 109_951_162_777_600L,
                IsActiveUploadTarget = true
            });

            var loaded = Assert.Single(await db.GetAccountsAsync());
            Assert.Equal(0L, loaded.QuotaTotalBytes);
            Assert.False(loaded.HasQuotaLimit);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { if (File.Exists(tempDb)) File.Delete(tempDb); } catch { }
        }
    }
}
