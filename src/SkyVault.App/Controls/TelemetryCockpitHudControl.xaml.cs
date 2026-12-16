using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SkyVault.Core.Localization;
using SkyVault.Core.Models;

namespace SkyVault.App.Controls;

public sealed partial class TelemetryCockpitHudControl : UserControl
{
    public TelemetryCockpitHudControl()
    {
        InitializeComponent();
    }

    public void ApplyFrame(TelemetryFrame frame)
    {
        HudAltText.Text = frame.RelativeAltitudeMeters.HasValue ? $"ALT (H): {frame.RelativeAltitudeMeters.Value:0.0} m" : "ALT (H): --";
        HudDistText.Text = frame.DistanceMeters.HasValue ? $"DIST (D): {frame.DistanceMeters.Value:0.0} m" : "DIST (D): --";
        HudSpeedText.Text = frame.SpeedMps.HasValue ? $"SPD (DS): {frame.SpeedMps.Value:0.0} m/s" : "SPD (DS): --";
        HudVertSpeedText.Text = frame.VerticalSpeedMps.HasValue ? $"V-SPD (HS): {frame.VerticalSpeedMps.Value:0.0} m/s" : "V-SPD (HS): --";
        HudGpsText.Text = frame.HasGps
            ? $"GPS: {frame.Latitude:0.00000}, {frame.Longitude:0.00000}"
            : LocalizationService.Instance["ViewerGpsUnavailable"];

        string iso = frame.Iso.HasValue ? $"ISO {frame.Iso.Value}" : "ISO --";
        string sh = !string.IsNullOrWhiteSpace(frame.Shutter) ? frame.Shutter : "--";
        string fn = frame.FNumber.HasValue ? $"f/{frame.FNumber.Value:0.0}" : "";
        string ev = frame.Ev.HasValue ? $"EV {frame.Ev.Value:+0.0;-0.0;0}" : "EV 0";
        HudCameraText.Text = $"{iso}  |  {sh}  {(string.IsNullOrEmpty(fn) ? "" : $"|  {fn}  ")}|  {ev}";
    }

    public void SetCompactLayout(bool isCompact)
    {
        if (isCompact)
        {
            HudRootBorder.Padding = new Thickness(14, 9, 14, 9);
            HudContentStack.Spacing = 5;
            HudMetricsGrid.ColumnSpacing = 14;
            HudMetricsGrid.RowSpacing = 4;

            Grid.SetRow(HudAltGroup, 0);
            Grid.SetColumn(HudAltGroup, 0);
            Grid.SetRow(HudDistGroup, 0);
            Grid.SetColumn(HudDistGroup, 1);
            Grid.SetRow(HudSpeedGroup, 1);
            Grid.SetColumn(HudSpeedGroup, 0);
            Grid.SetRow(HudVertSpeedGroup, 1);
            Grid.SetColumn(HudVertSpeedGroup, 1);

            HudSecondaryPanel.Orientation = Orientation.Vertical;
            HudSecondaryPanel.Spacing = 2;

            HudAltText.FontSize = 12;
            HudDistText.FontSize = 12;
            HudSpeedText.FontSize = 12;
            HudVertSpeedText.FontSize = 12;
            HudGpsText.FontSize = 11;
            HudCameraText.FontSize = 11;
        }
        else
        {
            HudRootBorder.Padding = new Thickness(20, 12, 20, 12);
            HudContentStack.Spacing = 6;
            HudMetricsGrid.ColumnSpacing = 20;
            HudMetricsGrid.RowSpacing = 0;

            Grid.SetRow(HudAltGroup, 0);
            Grid.SetColumn(HudAltGroup, 0);
            Grid.SetRow(HudDistGroup, 0);
            Grid.SetColumn(HudDistGroup, 1);
            Grid.SetRow(HudSpeedGroup, 0);
            Grid.SetColumn(HudSpeedGroup, 2);
            Grid.SetRow(HudVertSpeedGroup, 0);
            Grid.SetColumn(HudVertSpeedGroup, 3);

            HudSecondaryPanel.Orientation = Orientation.Horizontal;
            HudSecondaryPanel.Spacing = 20;

            HudAltText.FontSize = 13;
            HudDistText.FontSize = 13;
            HudSpeedText.FontSize = 13;
            HudVertSpeedText.FontSize = 13;
            HudGpsText.FontSize = 12;
            HudCameraText.FontSize = 12;
        }
    }
}
