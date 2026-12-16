using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SkyVault.Core.Models;

namespace SkyVault.App.Views.Timeline;

public sealed partial class TimelineDateHudControl : UserControl
{
    public TimelineDateHudControl()
    {
        InitializeComponent();
    }

    public void UpdateGroup(DateTimelineGroup group)
    {
        ArgumentNullException.ThrowIfNull(group);

        OnScreenDateText.Text = group.DateHeader;
        OnScreenClipCountText.Text = group.ClipCountText;

        if (group.HasLocation)
        {
            OnScreenLocationText.Text = group.LocationSummary;
            OnScreenLocationPanel.Visibility = Visibility.Visible;
        }
        else
        {
            OnScreenLocationText.Text = string.Empty;
            OnScreenLocationPanel.Visibility = Visibility.Collapsed;
        }
    }
}
