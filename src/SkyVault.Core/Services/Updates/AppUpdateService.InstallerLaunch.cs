using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using SkyVault.Core.Localization;

namespace SkyVault.Core.Services;

public sealed partial class AppUpdateService
{
    private const string InnoUninstallKeySubPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{8E9B7421-54C6-4D89-9E12-7D3F8B421A90}_is1";
    private const string InnoUninstallKeyWow64SubPath = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\{8E9B7421-54C6-4D89-9E12-7D3F8B421A90}_is1";

    /// <summary>
    /// Detects whether installing/updating <paramref name="targetDir"/> requires Administrative elevation
    /// and All-Users scope (either because it resides in a protected/non-writable folder OR because SkyVault
    /// was previously installed in HKLM All-Users mode, even into a custom directory such as C:\Program1).
    /// </summary>
    public static (bool NeedsElevation, bool IsAllUsersInstall) DetectInstallElevationRequirements(string targetDir)
    {
        string normalizedTarget = NormalizeDirectoryPath(targetDir);
        string programFiles = NormalizeDirectoryPath(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        string programFilesX86 = NormalizeDirectoryPath(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        string windowsDir = NormalizeDirectoryPath(Environment.GetFolderPath(Environment.SpecialFolder.Windows));

        bool isProtectedSystemDir =
            (!string.IsNullOrWhiteSpace(programFiles) && normalizedTarget.StartsWith(programFiles, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrWhiteSpace(programFilesX86) && normalizedTarget.StartsWith(programFilesX86, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrWhiteSpace(windowsDir) && normalizedTarget.StartsWith(windowsDir, StringComparison.OrdinalIgnoreCase));

        bool hasHklmInstall = false;
        bool hasHkcuInstallForTarget = false;

        if (OperatingSystem.IsWindows())
        {
            string? hkcuLocation = TryReadUninstallInstallLocation(HkeyCurrentUser, InnoUninstallKeySubPath);
            if (!string.IsNullOrWhiteSpace(hkcuLocation) &&
                string.Equals(NormalizeDirectoryPath(hkcuLocation), normalizedTarget, StringComparison.OrdinalIgnoreCase))
            {
                hasHkcuInstallForTarget = true;
            }

            string? hklmLocation = TryReadUninstallInstallLocation(HkeyLocalMachine, InnoUninstallKeySubPath)
                                   ?? TryReadUninstallInstallLocation(HkeyLocalMachine, InnoUninstallKeyWow64SubPath);
            if (!string.IsNullOrWhiteSpace(hklmLocation))
            {
                if (string.Equals(NormalizeDirectoryPath(hklmLocation), normalizedTarget, StringComparison.OrdinalIgnoreCase) ||
                    !hasHkcuInstallForTarget)
                {
                    hasHklmInstall = true;
                }
            }
            else if (!hasHkcuInstallForTarget &&
                     (RegistryKeyExists(HkeyLocalMachine, InnoUninstallKeySubPath) ||
                      RegistryKeyExists(HkeyLocalMachine, InnoUninstallKeyWow64SubPath)))
            {
                hasHklmInstall = true;
            }
        }

        bool targetWritable = IsDirectoryWritableByCurrentUser(normalizedTarget);
        bool isAllUsers = isProtectedSystemDir || hasHklmInstall || !targetWritable;
        bool needsElevation = isAllUsers;
        return (needsElevation, isAllUsers);
    }

    /// <summary>
    /// Prepares the self-cleaning PowerShell WPF Updater Progress Window script and JSON configuration.
    /// </summary>
    public (string ScriptPath, string ConfigPath, string ReadySignalPath) PrepareVisibleUpdaterFiles(VisibleUpdaterLaunchOptions options)
    {
        string targetDir = (options.CustomAppDirectory ?? AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var (needsElevation, isAllUsersInstall) = DetectInstallElevationRequirements(targetDir);

        Directory.CreateDirectory(_updatesStagingDir);
        string runId = Guid.NewGuid().ToString("N");
        string scriptPath = Path.Combine(_updatesStagingDir, $"apply_skyvault_update_{runId}.ps1");
        string configPath = Path.Combine(_updatesStagingDir, $"updater_config_{runId}.json");
        string readySignalPath = Path.Combine(_updatesStagingDir, $"updater_ready_{runId}.flag");
        string installLogPath = Path.Combine(_updatesStagingDir, $"inno_install_{runId}.log");
        string persistedFailureLogPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SkyVault",
            "Logs",
            "last_failed_update_install.log");

        var loc = LocalizationService.Instance;
        var configPayload = new
        {
            InstallerPath = options.InstallerExePath,
            TargetDir = targetDir,
            AppExePath = Path.Combine(targetDir, "SkyVault.exe"),
            CurrentProcessId = options.CurrentProcessId,
            NeedsElevation = needsElevation,
            IsAllUsersInstall = isAllUsersInstall,
            CurrentVersion = options.CurrentVersion,
            TargetVersion = options.TargetVersion,
            IsDarkTheme = options.IsDarkTheme,
            WindowLeft = options.WindowLeft,
            WindowTop = options.WindowTop,
            ReadySignalPath = readySignalPath,
            InstallLogPath = installLogPath,
            PersistedFailureLogPath = persistedFailureLogPath,
            ConfigPath = configPath,
            ScriptPath = scriptPath,
            WindowTitle = loc["UpdateWindowTitle"],
            Headline = loc.Format("UpdateWindowHeadlineFormat", options.TargetVersion),
            Subtitle = loc.Format("UpdateWindowVersionSubtitleFormat", options.CurrentVersion, options.TargetVersion),
            StepDownload = loc["UpdateStepDownload"],
            StepVerify = loc["UpdateStepVerify"],
            StepInstall = loc["UpdateStepInstall"],
            StepRelaunch = loc["UpdateStepRelaunch"],
            StageWaitingExit = loc["UpdateInstallerWaitingExit"],
            StageWaitingUac = loc["UpdateInstallerWaitingUac"],
            StageInstalling = loc["UpdateInstallerExtracting"],
            StageInstallingFilePrefix = loc["UpdateInstallerFilePrefix"],
            StageFinalizing = loc["UpdateInstallerFinalizing"],
            StageRelaunching = loc["UpdateInstallerRelaunching"],
            StageCompleted = loc["UpdateInstallerCompleted"],
            StageFailedFormat = loc["UpdateInstallerFailedFormat"],
            StageUacCancelled = loc["UpdateInstallerUacCancelled"],
            BtnClose = loc.Close,
            BtnReopen = loc["UpdateInstallerReopenBtn"]
        };

        File.WriteAllText(configPath, JsonSerializer.Serialize(configPayload, JsonOptions), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        File.WriteAllText(scriptPath, BuildVisibleUpdaterScript(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        return (scriptPath, configPath, readySignalPath);
    }

    /// <summary>
    /// Spawns a visible, SkyVault-branded WPF progress window (with automatic Inno Setup /SILENT fallback)
    /// that waits for the current SkyVault process to exit cleanly, installs the update while streaming live
    /// extraction progress, relaunches SkyVault with --post-update, and cleans up temporary files.
    /// </summary>
    public string LaunchVisibleUpdaterAndScheduleRestart(VisibleUpdaterLaunchOptions options)
    {
        var (scriptPath, configPath, readySignalPath) = PrepareVisibleUpdaterFiles(options);

        Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -STA -WindowStyle Hidden -File \"{scriptPath}\" -ConfigPath \"{configPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        });

        return readySignalPath;
    }

    /// <summary>
    /// Backward-compatible wrapper that delegates to the visible updater progress window.
    /// </summary>
    public void LaunchSilentUpdaterAndScheduleRestart(
        string installerExePath,
        int currentProcessId,
        string? customAppDirectory = null)
    {
        string currentVer = GetCurrentVersionString();
        LaunchVisibleUpdaterAndScheduleRestart(new VisibleUpdaterLaunchOptions(
            InstallerExePath: installerExePath,
            CurrentProcessId: currentProcessId,
            CurrentVersion: currentVer,
            TargetVersion: currentVer,
            CustomAppDirectory: customAppDirectory));
    }

    private static string NormalizeDirectoryPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    private static bool IsDirectoryWritableByCurrentUser(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            return true;
        }

        string probe = Path.Combine(dir, $".sv_upd_probe_{Environment.ProcessId}_{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(probe, [0x01]);
            File.Delete(probe);
            return true;
        }
        catch
        {
            try { if (File.Exists(probe)) File.Delete(probe); } catch { }
            return false;
        }
    }

    private static readonly UIntPtr HkeyCurrentUser = new(0x80000001u);
    private static readonly UIntPtr HkeyLocalMachine = new(0x80000002u);
    private const uint KeyRead = 0x20019;
    private const uint KeyWow6464Key = 0x0100;

    private static bool RegistryKeyExists(UIntPtr hKeyRoot, string subKey)
    {
        int rc = RegOpenKeyExW(hKeyRoot, subKey, 0, KeyRead | KeyWow6464Key, out IntPtr hKey);
        if (rc == 0 && hKey != IntPtr.Zero)
        {
            RegCloseKey(hKey);
            return true;
        }
        return false;
    }

    private static string? TryReadUninstallInstallLocation(UIntPtr hKeyRoot, string subKey)
    {
        int rc = RegOpenKeyExW(hKeyRoot, subKey, 0, KeyRead | KeyWow6464Key, out IntPtr hKey);
        if (rc != 0 || hKey == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            uint type = 0;
            uint sizeBytes = 0;
            rc = RegQueryValueExW(hKey, "InstallLocation", IntPtr.Zero, ref type, null, ref sizeBytes);
            if (rc != 0 || sizeBytes < 2 || sizeBytes > 4096)
            {
                return null;
            }

            byte[] buffer = new byte[sizeBytes];
            rc = RegQueryValueExW(hKey, "InstallLocation", IntPtr.Zero, ref type, buffer, ref sizeBytes);
            if (rc != 0)
            {
                return null;
            }

            return Encoding.Unicode.GetString(buffer, 0, (int)sizeBytes).TrimEnd('\0', ' ');
        }
        finally
        {
            RegCloseKey(hKey);
        }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegOpenKeyExW(
        UIntPtr hKey,
        string lpSubKey,
        uint ulOptions,
        uint samDesired,
        out IntPtr phkResult);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegQueryValueExW(
        IntPtr hKey,
        string lpValueName,
        IntPtr lpReserved,
        ref uint lpType,
        byte[]? lpData,
        ref uint lpcbData);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern int RegCloseKey(IntPtr hKey);
}
