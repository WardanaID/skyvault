using System.Text.Json;
using SkyVault.Core.Data;
using SkyVault.Core.Models;
using SkyVault.Core.Services;
using Xunit;

namespace SkyVault.Tests;

public sealed class SingleInstanceAndUpdaterTests
{
    [Fact]
    public async Task SingleInstanceGuard_BlocksSecondInstance_SignalsPrimary_AndReacquiresAfterDispose()
    {
        string uniqueKey = $"SkyVault_Test_{Guid.NewGuid():N}";
        using var activationSignal = new ManualResetEventSlim(false);

        using (var primary = SingleInstanceGuard.AcquireOrSignalExisting(uniqueKey, TimeSpan.Zero))
        {
            Assert.True(primary.IsPrimaryInstance);
            primary.SecondInstanceActivated += (_, _) => activationSignal.Set();

            // Use a dedicated OS thread so Windows Mutex thread-reentrancy cannot mask exclusion
            bool secondaryIsPrimary = await Task.Factory.StartNew(() =>
            {
                using var secondary = SingleInstanceGuard.AcquireOrSignalExisting(
                    uniqueKey,
                    TimeSpan.FromMilliseconds(150),
                    signalExistingOnConflict: true);
                return secondary.IsPrimaryInstance;
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            Assert.False(secondaryIsPrimary);
            Assert.True(activationSignal.Wait(TimeSpan.FromSeconds(3)), "Expected primary instance to receive activation signal from second instance.");
        }

        // After primary disposes, a new instance can acquire ownership cleanly
        using var third = SingleInstanceGuard.AcquireOrSignalExisting(uniqueKey, TimeSpan.Zero);
        Assert.True(third.IsPrimaryInstance);
    }

    [Fact]
    public void AppUpdateService_ReadsEmbeddedChangelog_AndMergesWithGitHubReleases()
    {
        var embedded = AppUpdateService.GetEmbeddedChangelogs(new Version(1, 2, 3));
        Assert.True(embedded.Count >= 7);
        Assert.Equal("1.2.3", embedded[0].Version);
        Assert.True(embedded[0].IsCurrentVersion);
        Assert.False(string.IsNullOrWhiteSpace(embedded[0].BodyMarkdown));

        const string ghReleasesJson = """
            [
              {
                "tag_name": "v1.3.0",
                "name": "SkyVault v1.3.0",
                "body": "### Fitur Baru\n- Jendela progres update\n- Single instance guard",
                "html_url": "https://github.com/WardanaID/skyvault/releases/tag/v1.3.0",
                "published_at": "2026-12-25T10:00:00Z",
                "draft": false
              },
              {
                "tag_name": "v1.3.1-draft",
                "name": "Draft",
                "body": "Should be ignored",
                "draft": true
              },
              {
                "tag_name": "v1.2.3",
                "name": "SkyVault v1.2.3",
                "body": "",
                "html_url": "https://github.com/WardanaID/skyvault/releases/tag/v1.2.3",
                "published_at": "2026-12-23T10:20:00Z",
                "draft": false
              }
            ]
            """;

        var remote = AppUpdateService.ParseGitHubReleasesJson(ghReleasesJson, new Version(1, 2, 3));
        Assert.Equal(2, remote.Count);
        Assert.Equal("1.3.0", remote[0].Version);

        var merged = AppUpdateService.MergeChangelogs(remote, embedded, new Version(1, 2, 3));
        Assert.True(merged.Count >= 8);
        Assert.Equal("1.3.0", merged[0].Version);
        Assert.Equal("1.2.3", merged[1].Version);
        // Empty body from remote v1.2.3 should fall back to non-empty embedded body
        Assert.False(string.IsNullOrWhiteSpace(merged[1].BodyMarkdown));

        string fullMarkdown = AppUpdateService.BuildFullChangelogMarkdown(merged);
        Assert.Contains("SkyVault v1.3.0", fullMarkdown);
        Assert.Contains("SkyVault v1.2.3", fullMarkdown);
        Assert.Contains("SkyVault v1.2.2", fullMarkdown);
        Assert.Contains("SkyVault v1.2.0", fullMarkdown);
        Assert.Contains("SkyVault v1.1.2", fullMarkdown);
        Assert.Contains("SkyVault v1.1.0", fullMarkdown);
        Assert.Contains("SkyVault v1.0.2", fullMarkdown);
    }

    [Fact]
    public async Task AppUpdateService_DetectsPostUpdateFromReceiptAndVersionBump_ButNotFreshInstall()
    {
        string tempStateDir = Path.Combine(Path.GetTempPath(), $"SkyVaultStateTest_{Guid.NewGuid():N}");
        try
        {
            var svc = new AppUpdateService(customStateDir: tempStateDir);

            // 1. Fresh install (empty LastSeenAppVersion, no receipt, no flag) -> no card
            var fresh = await svc.TryResolvePostUpdateNotificationAsync(
                lastSeenAppVersion: string.Empty,
                launchedFromPostUpdateFlag: false,
                currentVersionOverride: new Version(1, 1, 0),
                allowRemoteFetch: false);
            Assert.Null(fresh);

            // 2. Same version launch -> no card
            var sameVer = await svc.TryResolvePostUpdateNotificationAsync(
                lastSeenAppVersion: "1.1.0",
                launchedFromPostUpdateFlag: false,
                currentVersionOverride: new Version(1, 1, 0),
                allowRemoteFetch: false);
            Assert.Null(sameVer);

            // 3. In-app updater receipt -> triggers card once and clears receipt
            var release = new AppUpdateCheckResult(
                IsUpdateAvailable: true,
                CurrentVersion: "1.1.0",
                LatestVersion: "1.2.0",
                ReleaseTitle: "SkyVault v1.2.0",
                ReleaseNotes: "- Menambahkan jendela progres pembaruan\n- Menambahkan pencegahan instans ganda",
                HtmlReleaseUrl: "https://github.com/WardanaID/skyvault/releases/tag/v1.2.0",
                InstallerDownloadUrl: "https://example.com/setup.exe",
                InstallerFileName: "SkyVault-Setup-win-x64.exe",
                InstallerSizeBytes: 50_000_000,
                PortableDownloadUrl: null,
                ChecksumsDownloadUrl: null,
                PublishedAtUtc: new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc),
                StatusMessage: "OK");

            svc.SavePendingUpdateReceipt(release);
            Assert.NotNull(svc.TryReadPendingUpdateReceipt());

            var afterUpdate = await svc.TryResolvePostUpdateNotificationAsync(
                lastSeenAppVersion: "1.1.0",
                launchedFromPostUpdateFlag: true,
                currentVersionOverride: new Version(1, 2, 0),
                allowRemoteFetch: false);

            Assert.NotNull(afterUpdate);
            Assert.Equal("1.1.0", afterUpdate!.PreviousVersion);
            Assert.Equal("1.2.0", afterUpdate.CurrentVersion);
            Assert.Contains("jendela progres pembaruan", afterUpdate.ReleaseNotesMarkdown);
            Assert.Null(svc.TryReadPendingUpdateReceipt());

            // 4. Manual installer upgrade (no receipt, version increased from 1.0.2 -> 1.1.0)
            var manualUpgrade = await svc.TryResolvePostUpdateNotificationAsync(
                lastSeenAppVersion: "1.0.2",
                launchedFromPostUpdateFlag: false,
                currentVersionOverride: new Version(1, 1, 0),
                allowRemoteFetch: false);

            Assert.NotNull(manualUpgrade);
            Assert.Equal("1.0.2", manualUpgrade!.PreviousVersion);
            Assert.Equal("1.1.0", manualUpgrade.CurrentVersion);
            Assert.False(string.IsNullOrWhiteSpace(manualUpgrade.ReleaseNotesMarkdown));
        }
        finally
        {
            if (Directory.Exists(tempStateDir))
            {
                Directory.Delete(tempStateDir, recursive: true);
            }
        }
    }

    [Fact]
    public void AppUpdateService_PreparesVisibleUpdaterScriptAndConfig()
    {
        string tempStaging = Path.Combine(Path.GetTempPath(), $"SkyVaultUpdaterPrep_{Guid.NewGuid():N}");
        try
        {
            var svc = new AppUpdateService(customUpdatesStagingDir: tempStaging);
            var (scriptPath, configPath, readySignalPath) = svc.PrepareVisibleUpdaterFiles(new VisibleUpdaterLaunchOptions(
                InstallerExePath: @"C:\Temp\SkyVault-Setup-win-x64.exe",
                CurrentProcessId: 12345,
                CurrentVersion: "1.1.0",
                TargetVersion: "1.2.0",
                CustomAppDirectory: @"C:\Users\Tester\AppData\Local\Programs\SkyVault",
                IsDarkTheme: true,
                WindowLeft: 400,
                WindowTop: 220));

            Assert.True(File.Exists(scriptPath));
            Assert.True(File.Exists(configPath));
            Assert.False(string.IsNullOrWhiteSpace(readySignalPath));

            string psContent = File.ReadAllText(scriptPath);
            Assert.Contains("PresentationFramework", psContent);
            Assert.Contains("--post-update", psContent);
            Assert.Contains("/LOG=", psContent);
            Assert.Contains("/SILENT", psContent); // Fallback visible Inno Setup progress dialog
            Assert.Contains("/ALLUSERS", psContent);
            Assert.Contains("/CURRENTUSER", psContent);
            Assert.Contains("Stop-LingeringSkyVaultProcesses", psContent);
            Assert.Contains("exitCode -eq 5", psContent);

            using var cfgDoc = JsonDocument.Parse(File.ReadAllText(configPath));
            var root = cfgDoc.RootElement;
            Assert.Equal("1.1.0", root.GetProperty("CurrentVersion").GetString());
            Assert.Equal("1.2.0", root.GetProperty("TargetVersion").GetString());
            Assert.Equal(12345, root.GetProperty("CurrentProcessId").GetInt32());
            Assert.True(root.GetProperty("IsDarkTheme").GetBoolean());
            Assert.True(root.TryGetProperty("IsAllUsersInstall", out _));
            Assert.True(root.TryGetProperty("PersistedFailureLogPath", out _));
        }
        finally
        {
            if (Directory.Exists(tempStaging))
            {
                Directory.Delete(tempStaging, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SkyVaultDatabase_PersistsLastSeenAppVersionSetting()
    {
        string tempDb = Path.Combine(Path.GetTempPath(), $"skyvault_ver_test_{Guid.NewGuid():N}.db");
        try
        {
            var db = new SkyVaultDatabase(tempDb);
            await db.InitializeAsync();

            var settings = await db.LoadSettingsAsync();
            Assert.Equal(string.Empty, settings.LastSeenAppVersion);

            settings.LastSeenAppVersion = "1.1.0";
            await db.SaveSettingsAsync(settings);

            var reloaded = await db.LoadSettingsAsync();
            Assert.Equal("1.1.0", reloaded.LastSeenAppVersion);
        }
        finally
        {
            foreach (string path in new[] { tempDb, $"{tempDb}-wal", $"{tempDb}-shm" })
            {
                try { if (File.Exists(path)) File.Delete(path); } catch { }
            }
        }
    }
}
