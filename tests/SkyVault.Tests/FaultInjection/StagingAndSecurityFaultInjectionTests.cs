using System.Text;
using Google.Apis.Auth.OAuth2.Responses;
using SkyVault.Core.Models;
using SkyVault.Core.Services;
using Xunit;

namespace SkyVault.Tests;

public sealed class StagingAndSecurityFaultInjectionTests : FaultInjectionTestBase
{
    // =========================================================================
    // 4. STAGING FILE PROTECTION ON CANCEL & ATOMIC STAGING FAULT INJECTION
    // =========================================================================

    [Fact]
    public async Task StagingProtection_PreservesStagedFilesOnCancel_AndGuardsAgainstPostFormatSdCollision()
    {
        await _db.InitializeAsync();
        var stagingSvc = new StagingAndCleanupService(_db);

        string sdDir = Path.Combine(_tempDir, "FakeSD");
        string stgDir = Path.Combine(_tempDir, "StagingBuffer");
        Directory.CreateDirectory(sdDir);

        string sdMp4 = Path.Combine(sdDir, "DJI_0001.MP4");
        string sdSrt = Path.Combine(sdDir, "DJI_0001.SRT");
        byte[] flightABytes = Encoding.UTF8.GetBytes("FLIGHT_A_ORIGINAL_4K_DRONE_CLIP_DATA_123456");
        await File.WriteAllBytesAsync(sdMp4, flightABytes);
        await File.WriteAllTextAsync(sdSrt, "1\n00:00:00,000 --> 00:00:01,000\nALT: 80m");
        string flightAMd5 = await StreamingHashService.ComputeFileMd5Async(sdMp4);

        var item = new UnifiedFootageItem
        {
            FileName = "DJI_0001.MP4",
            SizeBytes = flightABytes.Length,
            Md5Checksum = flightAMd5,
            LocalFilePath = sdMp4,
            LocalSrtPath = sdSrt,
            CaptureTimeLocal = new DateTime(2026, 12, 1, 7, 15, 0)
        };

        string stagedMp4 = await stagingSvc.StageItemToPcAsync(item, stgDir);
        string stagedSrt = Path.ChangeExtension(stagedMp4, ".SRT");
        Assert.True(File.Exists(stagedMp4));
        Assert.True(File.Exists(stagedSrt));

        var job = new UploadJobRecord
        {
            JobId = "job_stg_1",
            FileName = "DJI_0001.MP4",
            SourcePath = sdMp4,
            CompanionSrtPath = sdSrt,
            StagingPath = stagedMp4,
            UseStaging = true,
            SizeBytes = flightABytes.Length,
            Md5Checksum = flightAMd5,
            Status = FootageSyncStatus.Uploading
        };

        // 1. Default cancel policy preserves staged file even while SD card is still inserted
        var resPolicy = await stagingSvc.CleanStagedCopyOnCancelAsync(job, allowDeleteWhenSourceVerifiedIntact: false);
        Assert.Equal(StagingCleanupDecision.PreservedByCancelPolicy, resPolicy.Decision);
        Assert.False(resPolicy.WasDeleted);
        Assert.True(File.Exists(stagedMp4));
        Assert.True(File.Exists(stagedSrt));

        // 2. Direct CleanStagedCopyIfPresent refuses to delete an unverified Uploading job
        var resUnverified = stagingSvc.CleanStagedCopyIfPresent(job);
        Assert.Equal(StagingCleanupDecision.PreservedAsOnlyRemainingCopy, resUnverified.Decision);
        Assert.False(resUnverified.WasDeleted);
        Assert.True(File.Exists(stagedMp4));

        // 3. Simulate SD card unplugged -> EVEN WITH allowDeleteWhenSourceVerifiedIntact=true, staging MUST be preserved!
        File.Delete(sdMp4);
        var resUnplugged = await stagingSvc.CleanStagedCopyOnCancelAsync(job, allowDeleteWhenSourceVerifiedIntact: true);
        Assert.Equal(StagingCleanupDecision.PreservedAsOnlyRemainingCopy, resUnplugged.Decision);
        Assert.False(resUnplugged.WasDeleted);
        Assert.True(File.Exists(stagedMp4));
        Assert.True(File.Exists(stagedSrt));

        // 4. Simulate SD card formatted and new Flight B clip created with SAME name and SAME byte length, different MD5!
        byte[] flightBBytes = Encoding.UTF8.GetBytes("FLIGHT_B_BRANDNEW_4K_DRONE_CLIP_DATA_999999");
        Assert.Equal(flightABytes.Length, flightBBytes.Length);
        await File.WriteAllBytesAsync(sdMp4, flightBBytes);

        var resCollision = await stagingSvc.CleanStagedCopyOnCancelAsync(job, allowDeleteWhenSourceVerifiedIntact: true);
        Assert.Equal(StagingCleanupDecision.PreservedAsOnlyRemainingCopy, resCollision.Decision);
        Assert.False(resCollision.WasDeleted);
        Assert.True(File.Exists(stagedMp4));

        // 5. Post-upload cleanup rejects synthetic or mismatched CloudFileRecord
        var badCloud = new CloudFileRecord
        {
            DriveFileId = "localfallback:123456",
            SizeBytes = flightABytes.Length,
            Md5Checksum = flightAMd5
        };
        var resBadCloud = stagingSvc.CleanStagedCopyAfterVerifiedUpload(job, badCloud);
        Assert.False(resBadCloud.WasDeleted);
        Assert.True(File.Exists(stagedMp4));

        // 6. Post-upload cleanup deletes staging ONLY after verified real Drive ID + matching size + matching MD5
        var goodCloud = new CloudFileRecord
        {
            DriveFileId = "1RealGoogleDriveFileId999",
            SizeBytes = flightABytes.Length,
            Md5Checksum = flightAMd5
        };
        var resVerified = stagingSvc.CleanStagedCopyAfterVerifiedUpload(job, goodCloud);
        Assert.Equal(StagingCleanupDecision.DeletedAfterCloudVerification, resVerified.Decision);
        Assert.True(resVerified.WasDeleted);
        Assert.False(File.Exists(stagedMp4));
        Assert.False(File.Exists(stagedSrt));
    }

    [Fact]
    public async Task StageItemToPc_CancelledMidCopy_RemovesPartialTempFile()
    {
        await _db.InitializeAsync();
        var stagingSvc = new StagingAndCleanupService(_db);

        string sdMp4 = Path.Combine(_tempDir, "DJI_LARGE_CANCEL.MP4");
        await File.WriteAllBytesAsync(sdMp4, new byte[4 * 1024 * 1024]);
        string stgDir = Path.Combine(_tempDir, "CancelStaging");

        using var cts = new CancellationTokenSource();
        var item = new UnifiedFootageItem
        {
            FileName = "DJI_LARGE_CANCEL.MP4",
            SizeBytes = 4 * 1024 * 1024,
            LocalFilePath = sdMp4
        };

        var cancelOnFirstChunk = new Progress<double>(_ => cts.Cancel());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            stagingSvc.StageItemToPcAsync(item, stgDir, cancelOnFirstChunk, cts.Token));

        Assert.Empty(Directory.GetFiles(stgDir));
    }

    // =========================================================================
    // 5. GOOGLE DRIVE TOKEN ENCRYPTION (DPAPI) & CORRUPTION FAULT INJECTION
    // =========================================================================

    [Fact]
    public async Task TokenEncryption_CustomOAuthDataStore_EncryptsAtRest_MigratesLegacyPlaintext_AndHandlesCorruption()
    {
        string tokenDir = Path.Combine(_tempDir, "CustomOAuthTokens");
        var store = new DpapiEncryptedDataStore(tokenDir);

        const string secretAccess = "ya29.SUPER_SECRET_OAUTH_ACCESS_TOKEN_12345";
        const string secretRefresh = "1//0g_SUPER_SECRET_REFRESH_TOKEN_67890";

        var token = new TokenResponse
        {
            AccessToken = secretAccess,
            RefreshToken = secretRefresh,
            TokenType = "Bearer",
            ExpiresInSeconds = 3600,
            Scope = "https://www.googleapis.com/auth/drive"
        };

        await store.StoreAsync("user", token);

        string[] storedFiles = Directory.GetFiles(tokenDir);
        string encFile = Assert.Single(storedFiles);
        Assert.EndsWith(DpapiEncryptedDataStore.EncryptedExtension, encFile, StringComparison.OrdinalIgnoreCase);

        // Verify raw file bytes on disk NEVER contain plaintext access_token or refresh_token!
        byte[] rawDiskBytes = await File.ReadAllBytesAsync(encFile);
        Assert.True(DpapiTokenProtector.IsProtectedBlob(rawDiskBytes));
        string rawAscii = Encoding.UTF8.GetString(rawDiskBytes);
        Assert.DoesNotContain(secretAccess, rawAscii, StringComparison.Ordinal);
        Assert.DoesNotContain(secretRefresh, rawAscii, StringComparison.Ordinal);

        // Round-trip read returns exact token fields
        var loaded = await store.GetAsync<TokenResponse>("user");
        Assert.NotNull(loaded);
        Assert.Equal(secretAccess, loaded.AccessToken);
        Assert.Equal(secretRefresh, loaded.RefreshToken);

        // Fault injection: corrupted ciphertext returns null cleanly instead of crashing app
        byte[] tampered = (byte[])rawDiskBytes.Clone();
        tampered[^1] ^= 0xFF;
        tampered[^5] ^= 0xAA;
        await File.WriteAllBytesAsync(encFile, tampered);
        var corruptedLoad = await store.GetAsync<TokenResponse>("user");
        Assert.Null(corruptedLoad);

        // Legacy plaintext FileDataStore auto-migration
        string legacyDir = Path.Combine(_tempDir, "LegacyOAuthTokens");
        Directory.CreateDirectory(legacyDir);
        string legacyKey = DpapiEncryptedDataStore.GenerateStoredKey("user", typeof(TokenResponse));
        string legacyFile = Path.Combine(legacyDir, legacyKey);
        await File.WriteAllTextAsync(
            legacyFile,
            $$"""{"access_token":"{{secretAccess}}","refresh_token":"{{secretRefresh}}","token_type":"Bearer","expires_in":3600}""");

        var migratingStore = new DpapiEncryptedDataStore(legacyDir);
        var migrated = await migratingStore.GetAsync<TokenResponse>("user");
        Assert.NotNull(migrated);
        Assert.Equal(secretAccess, migrated.AccessToken);
        Assert.Equal(secretRefresh, migrated.RefreshToken);
        Assert.False(File.Exists(legacyFile)); // Legacy plaintext file securely wiped!
        Assert.True(File.Exists(legacyFile + DpapiEncryptedDataStore.EncryptedExtension));
    }

    [Fact]
    public async Task TokenEncryption_RcloneVault_EncryptsAtRest_MigratesLegacyConf_CleansOrphans_AndHandlesCorruption()
    {
        await _db.InitializeAsync();
        string appRoot = Path.Combine(_tempDir, "RcloneEncryptedAppRoot");
        Directory.CreateDirectory(appRoot);

        const string secretAccess = "ya29.RCLONE_SECRET_ACCESS_TOKEN_ABCDE";
        const string secretRefresh = "1//0g_RCLONE_SECRET_REFRESH_TOKEN_XYZ";
        string tokenJson = $$"""{"access_token":"{{secretAccess}}","token_type":"Bearer","refresh_token":"{{secretRefresh}}","expiry":"2099-01-01T00:00:00Z"}""";

        // Plant an orphaned ephemeral config from a simulated crash + a legacy plaintext rclone_vault.conf
        string orphanEphemeral = Path.Combine(appRoot, ".rclone_ephemeral_deadbeef.conf");
        await File.WriteAllTextAsync(orphanEphemeral, "[sv_old]\ntype = drive\ntoken = stale");

        string legacyConf = Path.Combine(appRoot, "rclone_vault.conf");
        await File.WriteAllTextAsync(
            legacyConf,
            $"[sv_legacy_acc]\ntype = drive\nscope = drive\ntoken = {tokenJson}\n",
            Encoding.UTF8);

        var rcloneSvc = new RcloneDriveService(_db, appRoot);

        // Constructor MUST sweep orphan ephemeral files AND migrate plaintext rclone_vault.conf -> rclone_vault.dpapi!
        Assert.False(File.Exists(orphanEphemeral));
        Assert.False(File.Exists(legacyConf));
        Assert.True(File.Exists(rcloneSvc.EncryptedVaultPath));

        byte[] vaultBytes = await File.ReadAllBytesAsync(rcloneSvc.EncryptedVaultPath);
        Assert.True(DpapiTokenProtector.IsProtectedBlob(vaultBytes));
        string rawText = Encoding.UTF8.GetString(vaultBytes);
        Assert.DoesNotContain(secretAccess, rawText, StringComparison.Ordinal);
        Assert.DoesNotContain(secretRefresh, rawText, StringComparison.Ordinal);

        Assert.True(rcloneSvc.TryReadTokenFromVaultConfig("sv_legacy_acc", out string readAccess, out var expiry));
        Assert.Equal(secretAccess, readAccess);
        Assert.True(expiry.Year >= 2099);

        // Adding a new remote keeps disk encrypted and readable
        rcloneSvc.WriteOrUpdateDriveRemoteInConfig("sv_second_acc", tokenJson.Replace(secretAccess, "ya29.SECOND_ACCOUNT_TOKEN"));
        Assert.True(rcloneSvc.TryReadTokenFromVaultConfig("sv_second_acc", out string secondAccess, out _));
        Assert.Equal("ya29.SECOND_ACCOUNT_TOKEN", secondAccess);
        Assert.False(File.Exists(legacyConf));

        // Removing remote deletes only that remote
        rcloneSvc.RemoveRemoteFromConfig("sv_second_acc");
        Assert.False(rcloneSvc.TryReadTokenFromVaultConfig("sv_second_acc", out _, out _));
        Assert.True(rcloneSvc.TryReadTokenFromVaultConfig("sv_legacy_acc", out _, out _));

        // Fault injection: corrupted vault blob fails safely without throwing
        await File.WriteAllBytesAsync(rcloneSvc.EncryptedVaultPath, [0x01, 0x02, 0x03, 0x04]);
        Assert.False(rcloneSvc.TryReadTokenFromVaultConfig("sv_legacy_acc", out _, out _));
    }
}
