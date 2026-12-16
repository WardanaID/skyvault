using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SkyVault.Core.Localization;

namespace SkyVault.Core.Services;

public sealed partial class AppUpdateService
{
    /// <summary>
    /// Prepares the self-cleaning PowerShell WPF Updater Progress Window script and JSON configuration.
    /// </summary>
    public (string ScriptPath, string ConfigPath, string ReadySignalPath) PrepareVisibleUpdaterFiles(VisibleUpdaterLaunchOptions options)
    {
        string targetDir = (options.CustomAppDirectory ?? AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        bool needsElevation =
            (!string.IsNullOrWhiteSpace(programFiles) && targetDir.StartsWith(programFiles, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrWhiteSpace(programFilesX86) && targetDir.StartsWith(programFilesX86, StringComparison.OrdinalIgnoreCase));

        Directory.CreateDirectory(_updatesStagingDir);
        string runId = Guid.NewGuid().ToString("N");
        string scriptPath = Path.Combine(_updatesStagingDir, $"apply_skyvault_update_{runId}.ps1");
        string configPath = Path.Combine(_updatesStagingDir, $"updater_config_{runId}.json");
        string readySignalPath = Path.Combine(_updatesStagingDir, $"updater_ready_{runId}.flag");
        string installLogPath = Path.Combine(_updatesStagingDir, $"inno_install_{runId}.log");

        var loc = LocalizationService.Instance;
        var configPayload = new
        {
            InstallerPath = options.InstallerExePath,
            TargetDir = targetDir,
            AppExePath = Path.Combine(targetDir, "SkyVault.exe"),
            CurrentProcessId = options.CurrentProcessId,
            NeedsElevation = needsElevation,
            CurrentVersion = options.CurrentVersion,
            TargetVersion = options.TargetVersion,
            IsDarkTheme = options.IsDarkTheme,
            WindowLeft = options.WindowLeft,
            WindowTop = options.WindowTop,
            ReadySignalPath = readySignalPath,
            InstallLogPath = installLogPath,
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
}
