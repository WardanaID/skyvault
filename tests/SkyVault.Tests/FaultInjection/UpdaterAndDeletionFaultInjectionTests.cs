using System.Net;
using System.Security.Cryptography;
using System.Text;
using SkyVault.Core.Models;
using SkyVault.Core.Services;
using Xunit;

namespace SkyVault.Tests;

public sealed class UpdaterAndDeletionFaultInjectionTests : FaultInjectionTestBase
{
    // =========================================================================
    // 2. STRICT FAIL-CLOSED SHA-256 AUTO-UPDATER FAULT INJECTION
    // =========================================================================

    [Fact]
    public async Task Updater_StrictSha256_SucceedsWhenPeHeaderAndManifestHashMatch()
    {
        string stagingDir = Path.Combine(_tempDir, "upd_ok");
        byte[] validPe = [(byte)'M', (byte)'Z', 0x90, 0x00, 0x03, 0x00, 0x00, 0x00, 0x04, 0x00];
        string expectedSha = Convert.ToHexStringLower(SHA256.HashData(validPe));
        string manifest = $"{expectedSha}  SkyVault-Setup-win-x64.exe\n";

        var handler = new FaultHttpHandler((req, _) =>
        {
            string url = req.RequestUri!.ToString();
            if (url.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(validPe) });
            if (url.EndsWith("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(manifest, Encoding.UTF8) });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var svc = new AppUpdateService(customStateDir: _tempDir, customUpdatesStagingDir: stagingDir, httpMessageHandler: handler);
        var release = BuildRelease(validPe.Length, checksumUrl: "https://github.com/WardanaID/skyvault/releases/download/v2.0.0/SHA256SUMS.txt");

        string downloadedPath = await svc.DownloadAndVerifyInstallerAsync(release, null);

        Assert.True(File.Exists(downloadedPath));
        Assert.Equal(validPe, await File.ReadAllBytesAsync(downloadedPath));
        Assert.Empty(Directory.GetFiles(stagingDir, "*.part"));
    }

    [Fact]
    public async Task Updater_StrictSha256_FailsClosedOnMissingManifest_HttpErrors_MissingEntry_Mismatch_InvalidPe_InsecureUrl_AndNetDrop()
    {
        byte[] validPe = [(byte)'M', (byte)'Z', 0x90, 0x00, 0x11, 0x22, 0x33, 0x44];
        string wrongSha = new string('a', 64);

        // Case 1: Missing ChecksumsDownloadUrl -> strictly rejected BEFORE download
        string dir1 = Path.Combine(_tempDir, "upd_no_manifest");
        int requestsMade = 0;
        var svcNoManifest = new AppUpdateService(customUpdatesStagingDir: dir1, httpMessageHandler: new FaultHttpHandler((_, _) =>
        {
            requestsMade++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(validPe) });
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            svcNoManifest.DownloadAndVerifyInstallerAsync(BuildRelease(validPe.Length, checksumUrl: null), null));
        Assert.Equal(0, requestsMade);

        // Case 2: SHA256SUMS.txt returns HTTP 404 -> fails closed & deletes .part
        string dir2 = Path.Combine(_tempDir, "upd_sum_404");
        var svcSum404 = new AppUpdateService(customUpdatesStagingDir: dir2, httpMessageHandler: new FaultHttpHandler((req, _) =>
            req.RequestUri!.ToString().EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(validPe) })
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            svcSum404.DownloadAndVerifyInstallerAsync(BuildRelease(validPe.Length), null));
        Assert.Empty(Directory.GetFiles(dir2));

        // Case 3: SHA256SUMS.txt does not contain entry for SkyVault-Setup-win-x64.exe -> fails closed & deletes .part
        string dir3 = Path.Combine(_tempDir, "upd_sum_missing_entry");
        var svcMissingEntry = new AppUpdateService(customUpdatesStagingDir: dir3, httpMessageHandler: new FaultHttpHandler((req, _) =>
            req.RequestUri!.ToString().EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(validPe) })
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{wrongSha}  other-file.zip\n") })));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            svcMissingEntry.DownloadAndVerifyInstallerAsync(BuildRelease(validPe.Length), null));
        Assert.Empty(Directory.GetFiles(dir3));

        // Case 4: SHA-256 hash mismatch -> fails closed & deletes .part
        string dir4 = Path.Combine(_tempDir, "upd_sha_mismatch");
        var svcMismatch = new AppUpdateService(customUpdatesStagingDir: dir4, httpMessageHandler: new FaultHttpHandler((req, _) =>
            req.RequestUri!.ToString().EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(validPe) })
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{wrongSha}  SkyVault-Setup-win-x64.exe\n") })));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            svcMismatch.DownloadAndVerifyInstallerAsync(BuildRelease(validPe.Length), null));
        Assert.Empty(Directory.GetFiles(dir4));

        // Case 5: Non-PE payload (HTML error masquerading as 200 OK) -> fails closed & deletes .part
        string dir5 = Path.Combine(_tempDir, "upd_non_pe");
        byte[] fakeHtml = Encoding.UTF8.GetBytes("<html>502 Bad Gateway</html>");
        string htmlSha = Convert.ToHexStringLower(SHA256.HashData(fakeHtml));
        var svcNonPe = new AppUpdateService(customUpdatesStagingDir: dir5, httpMessageHandler: new FaultHttpHandler((req, _) =>
            req.RequestUri!.ToString().EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(fakeHtml) })
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{htmlSha}  SkyVault-Setup-win-x64.exe\n") })));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            svcNonPe.DownloadAndVerifyInstallerAsync(BuildRelease(fakeHtml.Length), null));
        Assert.Empty(Directory.GetFiles(dir5));

        // Case 6: Insecure http:// URL -> rejected
        string dir6 = Path.Combine(_tempDir, "upd_http");
        var svcInsecure = new AppUpdateService(customUpdatesStagingDir: dir6, httpMessageHandler: new FaultHttpHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            svcInsecure.DownloadAndVerifyInstallerAsync(
                BuildRelease(validPe.Length, installerUrl: "http://github.com/WardanaID/skyvault/releases/download/v2.0.0/SkyVault-Setup-win-x64.exe"),
                null));

        // Case 7: Mid-stream download exception -> cleans up .part file
        string dir7 = Path.Combine(_tempDir, "upd_drop");
        var svcDrop = new AppUpdateService(customUpdatesStagingDir: dir7, httpMessageHandler: new FaultHttpHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new FaultingReadStream(validPe, failAfterBytes: 4))
            })));
        await Assert.ThrowsAsync<IOException>(() =>
            svcDrop.DownloadAndVerifyInstallerAsync(BuildRelease(validPe.Length), null));
        Assert.Empty(Directory.GetFiles(dir7));
    }

    // =========================================================================
    // 3. MANDATORY LIVE VERIFICATION BEFORE DELETION FAULT INJECTION
    // =========================================================================

    [Fact]
    public async Task FreeUpSpace_MandatoryLiveVerification_FailsClosedOnNullVerifier_NetworkFault_AndLocalSizeDrift()
    {
        await _db.InitializeAsync();
        var cleanup = new StagingAndCleanupService(_db);

        // Tamper DB setting to False -> LoadSettingsAsync MUST still enforce VerifyLiveBeforeDelete == true
        await _db.SaveSettingsAsync(new AppSettingsModel());
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(_tempDir, "fault_test.db")}"))
        {
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE app_settings SET SettingValue = 'False' WHERE SettingKey = 'VerifyLiveBeforeDelete'";
            await cmd.ExecuteNonQueryAsync();
        }
        var loadedSettings = await _db.LoadSettingsAsync();
        Assert.True(loadedSettings.VerifyLiveBeforeDelete);

        string mp4 = Path.Combine(_tempDir, "DJI_LIVE_GUARD.MP4");
        byte[] content = Encoding.UTF8.GetBytes("PRECIOUS_4K_DRONE_CLIP_PROTECTED_BY_LIVE_VERIFY");
        await File.WriteAllBytesAsync(mp4, content);
        string md5 = await StreamingHashService.ComputeFileMd5Async(mp4);

        var verifiedItem = new UnifiedFootageItem
        {
            FileName = "DJI_LIVE_GUARD.MP4",
            SizeBytes = content.Length,
            Md5Checksum = md5,
            CloudMd5Checksum = md5,
            LocalFilePath = mp4,
            CloudFileId = "1RealGoogleDriveFileId123",
            CloudAccountId = "acc_1",
            CloudAccountEmail = "pilot@gmail.com",
            SyncStatus = FootageSyncStatus.SyncedBoth
        };

        // Synthetic localfallback ID MUST be locked out of plan!
        string fallbackMp4 = Path.Combine(_tempDir, "DJI_SYNTHETIC.MP4");
        await File.WriteAllBytesAsync(fallbackMp4, content);
        var syntheticItem = new UnifiedFootageItem
        {
            FileName = "DJI_SYNTHETIC.MP4",
            SizeBytes = content.Length,
            Md5Checksum = md5,
            CloudMd5Checksum = md5,
            LocalFilePath = fallbackMp4,
            CloudFileId = "localfallback:0123456789abcdef0123456789abcdef",
            CloudAccountId = "acc_1",
            SyncStatus = FootageSyncStatus.SyncedBoth
        };

        var plan = cleanup.BuildFreeUpSpacePlan(_tempDir, [verifiedItem, syntheticItem]);
        Assert.Single(plan.VerifiedCandidates);
        Assert.Equal(1, plan.LockedUnuploadedCount);

        // 1. Null liveVerifier is strictly forbidden (cannot bypass!)
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            cleanup.ExecuteFreeUpSpaceAsync(plan, liveVerifier: null!));
        Assert.True(File.Exists(mp4));

        // 2. Network exception during live verification -> FAIL-CLOSED (file skipped & preserved!)
        var (delNetErr, _, skipNetErr) = await cleanup.ExecuteFreeUpSpaceAsync(
            plan,
            liveVerifier: (_, _, _, _, _) => throw new HttpRequestException("Simulated offline network during live verify"));
        Assert.Equal(0, delNetErr);
        Assert.Equal(1, skipNetErr);
        Assert.True(File.Exists(mp4));

        // 3. Local file mutated on disk between plan and delete -> size drift caught & preserved!
        await File.WriteAllBytesAsync(mp4, Encoding.UTF8.GetBytes("MODIFIED_SHORTER"));
        bool verifierInvoked = false;
        var (delDrift, _, skipDrift) = await cleanup.ExecuteFreeUpSpaceAsync(
            plan,
            liveVerifier: (_, _, _, _, _) =>
            {
                verifierInvoked = true;
                return Task.FromResult(true);
            });
        Assert.Equal(0, delDrift);
        Assert.Equal(1, skipDrift);
        Assert.False(verifierInvoked);
        Assert.True(File.Exists(mp4));
    }
}
