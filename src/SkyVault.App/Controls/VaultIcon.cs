using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace SkyVault.App.Controls;

public enum VaultSymbol
{
    Grid,
    HardDrive,
    SdCard,
    ArrowSync,
    Cloud,
    CloudCheckmark,
    ArrowUpload,
    ArrowDownload,
    ArrowUp,
    Flash,
    Settings,
    Warning,
    Broom,
    ArrowClockwise,
    Folder,
    FolderAdd,
    MoveToFolder,
    Video,
    Play,
    Pause,
    Dismiss,
    ArrowLeft,
    ChevronLeft,
    ChevronRight,
    ChevronDown,
    ChevronUp,
    Edit,
    TopSpeed,
    Open,
    Info,
    Location,
    ShieldCheckmark,
    Key,
    PersonAdd,
    Star,
    StarOutline,
    Tag,
    Delete,
    BookOpen,
    DocumentArrowUp,
    LockClosed,
    Clock,
    Search,
    Copy,
    Add,
    Remove,
    Expand,
    Collapse,
    Target,
    MapLayers,
    FlightMap,
    List,
    Pin,
    SwitchPosition,
    World,
    Calendar,
    MinimizeToTray,
    Power,
    Undo
}

/// <summary>
/// Native Windows vector FontIcon backed directly by OS system icon fonts (Segoe Fluent Icons / Segoe MDL2 Assets).
/// </summary>
public sealed class VaultIcon : FontIcon
{
    private static readonly FontFamily SystemIconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");

    public static readonly DependencyProperty SymbolProperty = DependencyProperty.Register(
        nameof(Symbol),
        typeof(VaultSymbol),
        typeof(VaultIcon),
        new PropertyMetadata(VaultSymbol.Info, OnSymbolChanged));

    public VaultSymbol Symbol
    {
        get => (VaultSymbol)GetValue(SymbolProperty);
        set => SetValue(SymbolProperty, value);
    }

    public VaultIcon()
    {
        FontFamily = SystemIconFont;
        Glyph = MapGlyph(VaultSymbol.Info);
    }

    private static void OnSymbolChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is VaultIcon icon && e.NewValue is VaultSymbol sym)
        {
            icon.Glyph = MapGlyph(sym);
        }
    }

    public static string MapGlyph(VaultSymbol symbol) => symbol switch
    {
        VaultSymbol.Grid => "\uE80A",
        VaultSymbol.HardDrive => "\uEDA2",
        VaultSymbol.SdCard => "\uE7F1",
        VaultSymbol.ArrowSync => "\uE895",
        VaultSymbol.Cloud => "\uE753",
        VaultSymbol.CloudCheckmark => "\uE73E",
        VaultSymbol.ArrowUpload => "\uE898",
        VaultSymbol.ArrowDownload => "\uE896",
        VaultSymbol.ArrowUp => "\uE74A",
        VaultSymbol.Flash => "\uE945",
        VaultSymbol.Settings => "\uE713",
        VaultSymbol.Warning => "\uE7BA",
        VaultSymbol.Broom => "\uEA99",
        VaultSymbol.ArrowClockwise => "\uE72C",
        VaultSymbol.Folder => "\uE8B7",
        VaultSymbol.FolderAdd => "\uE8F4",
        VaultSymbol.MoveToFolder => "\uE8DE",
        VaultSymbol.Video => "\uE714",
        VaultSymbol.Play => "\uE768",
        VaultSymbol.Pause => "\uE769",
        VaultSymbol.Dismiss => "\uE711",
        VaultSymbol.ArrowLeft => "\uE72B",
        VaultSymbol.ChevronLeft => "\uE76B",
        VaultSymbol.ChevronRight => "\uE76C",
        VaultSymbol.ChevronDown => "\uE70D",
        VaultSymbol.ChevronUp => "\uE70E",
        VaultSymbol.Edit => "\uE70F",
        VaultSymbol.TopSpeed => "\uEC4A",
        VaultSymbol.Open => "\uE8A7",
        VaultSymbol.Info => "\uE946",
        VaultSymbol.Location => "\uE707",
        VaultSymbol.ShieldCheckmark => "\uEA18",
        VaultSymbol.Key => "\uE8D7",
        VaultSymbol.PersonAdd => "\uE8FA",
        VaultSymbol.Star => "\uE735",
        VaultSymbol.StarOutline => "\uE734",
        VaultSymbol.Tag => "\uE8EC",
        VaultSymbol.Delete => "\uE74D",
        VaultSymbol.BookOpen => "\uE774",
        VaultSymbol.DocumentArrowUp => "\uE8A5",
        VaultSymbol.LockClosed => "\uE72E",
        VaultSymbol.Clock => "\uE823",
        VaultSymbol.Search => "\uE721",
        VaultSymbol.Copy => "\uE8C8",
        VaultSymbol.Add => "\uE710",
        VaultSymbol.Remove => "\uE738",
        VaultSymbol.Expand => "\uE740",
        VaultSymbol.Collapse => "\uE73F",
        VaultSymbol.Target => "\uE81D",
        VaultSymbol.MapLayers => "\uE81E",
        VaultSymbol.FlightMap => "\uE826",
        VaultSymbol.List => "\uEA37",
        VaultSymbol.Pin => "\uE718",
        VaultSymbol.SwitchPosition => "\uE8AB",
        VaultSymbol.World => "\uE909",
        VaultSymbol.Calendar => "\uE787",
        VaultSymbol.MinimizeToTray => "\uE90E",
        VaultSymbol.Power => "\uE7E8",
        VaultSymbol.Undo => "\uE7A7",
        _ => "\uE946"
    };
}
