using Microsoft.UI.Xaml.Media.Imaging;

namespace SkyVault.App.Services;

/// <summary>
/// Bounded UI-thread LRU cache for decoded timeline card thumbnails.
/// Eliminates redundant disk I/O and WIC decoding during rapid back-and-forth scrolling
/// while capping decoded GPU texture memory to a predictable footprint.
/// </summary>
public sealed class ThumbnailBitmapCache
{
    private const int DefaultCapacity = 220;
    private const int DefaultDecodePixelWidth = 320;

    public static ThumbnailBitmapCache Shared { get; } = new(DefaultCapacity);

    private readonly int _capacity;
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<CacheEntry> _lru = new();

    private readonly record struct CacheEntry(string Path, BitmapImage Image);

    public ThumbnailBitmapCache(int capacity = DefaultCapacity)
    {
        _capacity = Math.Max(32, capacity);
    }

    public BitmapImage? GetOrCreate(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (_map.TryGetValue(path, out var existingNode))
        {
            _lru.Remove(existingNode);
            _lru.AddFirst(existingNode);
            return existingNode.Value.Image;
        }

        try
        {
            var bmp = new BitmapImage
            {
                DecodePixelWidth = DefaultDecodePixelWidth,
                DecodePixelType = DecodePixelType.Physical,
                AutoPlay = false,
                CreateOptions = BitmapCreateOptions.None
            };
            bmp.UriSource = new Uri(path, UriKind.Absolute);

            var node = new LinkedListNode<CacheEntry>(new CacheEntry(path, bmp));
            _lru.AddFirst(node);
            _map[path] = node;

            while (_lru.Count > _capacity && _lru.Last is { } tail)
            {
                _lru.RemoveLast();
                _map.Remove(tail.Value.Path);
            }

            return bmp;
        }
        catch
        {
            return null;
        }
    }

    public void Invalidate(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (_map.TryGetValue(path, out var node))
        {
            _lru.Remove(node);
            _map.Remove(path);
        }
    }

    public void Clear()
    {
        _lru.Clear();
        _map.Clear();
    }
}
