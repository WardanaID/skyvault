namespace SkyVault.Core.Models;

public sealed class AppSettingsModel
{
    public string LanguageCode { get; set; } = "id-ID";
    public string ThemeMode { get; set; } = "Dark";
    public string StagingFolderPath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SkyVault",
        "Staging");
    public bool AutoCleanStaging { get; set; } = true;
    public long BandwidthLimitKbps { get; set; } = 0; // 0 = Unlimited
    public bool SyncProxyFiles { get; set; } = false;
    public bool MinimizeToTray { get; set; } = true;
    /// <summary>
    /// Always enforced (mandatory) to prevent data loss when a cloud copy was deleted or trashed externally.
    /// </summary>
    public bool VerifyLiveBeforeDelete { get => true; set { } }
    public string DefaultSessionLabel { get; set; } = string.Empty;
    public CloudStreamQuality CloudStreamQuality { get; set; } = CloudStreamQuality.Auto;
    public bool AutoCheckUpdates { get; set; } = true;
    public string LastSeenAppVersion { get; set; } = string.Empty;
    public int UiScalePercent { get; set; } = Services.UiScalingPolicy.DefaultUiScalePercent;
    public int TextScalePercent { get; set; } = Services.UiScalingPolicy.DefaultTextScalePercent;
}
