using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SkyVault.App.Controls;
using SkyVault.Core.Localization;
using SkyVault.Core.Models;
using Windows.UI;

namespace SkyVault.App.Converters;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        bool flag = value is bool b && b;
        if (parameter is string s && s.Equals("Invert", StringComparison.OrdinalIgnoreCase))
        {
            flag = !flag;
        }
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        value is Visibility.Visible;
}

public sealed class NullOrEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        bool hasValue = value switch
        {
            null => false,
            string str => !string.IsNullOrWhiteSpace(str),
            int n => n > 0,
            long l => l > 0,
            _ => true
        };

        if (parameter is string s && s.Equals("Invert", StringComparison.OrdinalIgnoreCase))
        {
            hasValue = !hasValue;
        }
        return hasValue ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}

public sealed class FilePathToImageSourceConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is not string path || string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var bmp = new BitmapImage
            {
                DecodePixelWidth = 360
            };
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}

public sealed class SyncStatusToBadgeBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush AmberBrush = new(Color.FromArgb(235, 217, 119, 6));
    private static readonly SolidColorBrush CyanBrush = new(Color.FromArgb(235, 2, 132, 199));
    private static readonly SolidColorBrush EmeraldBrush = new(Color.FromArgb(235, 5, 150, 105));
    private static readonly SolidColorBrush CloudSlateBrush = new(Color.FromArgb(225, 15, 118, 110));
    private static readonly SolidColorBrush MutedBrush = new(Color.FromArgb(220, 71, 85, 105));
    private static readonly SolidColorBrush DangerBrush = new(Color.FromArgb(235, 220, 38, 38));

    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is not FootageSyncStatus status) return MutedBrush;
        return status switch
        {
            FootageSyncStatus.LocalOnly => AmberBrush,
            FootageSyncStatus.Staging or FootageSyncStatus.Queued or FootageSyncStatus.Uploading => CyanBrush,
            FootageSyncStatus.SyncedBoth => EmeraldBrush,
            FootageSyncStatus.CloudOnly => CloudSlateBrush,
            FootageSyncStatus.Paused => MutedBrush,
            FootageSyncStatus.Error => DangerBrush,
            _ => MutedBrush
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}

public sealed class SyncStatusToLabelConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is not FootageSyncStatus status) return string.Empty;
        var loc = LocalizationService.Instance;
        return status switch
        {
            FootageSyncStatus.LocalOnly => loc["BadgeLocalOnly"],
            FootageSyncStatus.Staging => loc["BadgeStaging"],
            FootageSyncStatus.Queued or FootageSyncStatus.Uploading => loc["BadgeUploading"],
            FootageSyncStatus.SyncedBoth => loc["BadgeSyncedBoth"],
            FootageSyncStatus.CloudOnly => loc["BadgeCloudOnly"],
            FootageSyncStatus.Paused => loc["BadgePaused"],
            FootageSyncStatus.Error => loc["BadgeError"],
            _ => status.ToString()
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}

public sealed class SyncStatusToSymbolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is not FootageSyncStatus status) return VaultSymbol.Info;
        return status switch
        {
            FootageSyncStatus.LocalOnly => VaultSymbol.Warning,
            FootageSyncStatus.Staging => VaultSymbol.Flash,
            FootageSyncStatus.Queued => VaultSymbol.Clock,
            FootageSyncStatus.Uploading => VaultSymbol.ArrowUpload,
            FootageSyncStatus.SyncedBoth => VaultSymbol.CloudCheckmark,
            FootageSyncStatus.CloudOnly => VaultSymbol.Cloud,
            FootageSyncStatus.Paused => VaultSymbol.Pause,
            FootageSyncStatus.Error => VaultSymbol.Warning,
            _ => VaultSymbol.Info
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}

public sealed class DriveEntrySymbolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is not DriveExplorerItem item) return VaultSymbol.DocumentArrowUp;
        if (item.IsDirectory) return VaultSymbol.Folder;

        string ext = Path.GetExtension(item.Name).ToLowerInvariant();
        return ext switch
        {
            ".mp4" or ".mov" or ".lrf" or ".lrv" => VaultSymbol.Video,
            ".srt" => VaultSymbol.TopSpeed,
            _ => VaultSymbol.DocumentArrowUp
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}
