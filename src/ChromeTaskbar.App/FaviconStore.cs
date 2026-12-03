using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ChromeTaskbar.Contracts;

namespace ChromeTaskbar.App;

/// <summary>
/// Last captured favicon per window and tab title (UI thread only). A read without a capture (minimized window, collapsed
/// group) keeps the previous icon of a tab that is still open; titles that disappeared from the window are dropped.
/// Behind that, the most recent capture per title (any window, bounded LRU) is the fallback, and it is persisted so icons
/// survive closing a window, a Chrome restart and an app restart.
/// </summary>
public sealed class FaviconStore
{
    public const int MaxRecent = 256;

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChromeTaskbar", "favicons.json");

    private readonly Dictionary<WindowKey, Dictionary<string, ImageSource>> _byWindow = new();
    private readonly ConditionalWeakTable<TabIcon, ImageSource> _images = new();
    private readonly ConditionalWeakTable<TabSnapshot, object> _applied = new();
    private readonly Dictionary<string, LinkedListNode<(string Title, TabIcon Icon)>> _recent = new();
    private readonly LinkedList<(string Title, TabIcon Icon)> _lru = new(); // most recent first

    /// <summary>True when the title fallback changed since the last <see cref="Save"/>.</summary>
    public bool IsDirty { get; private set; }

    public void Update(TabSnapshot snapshot)
    {
        if (snapshot.Availability != TabAvailability.Available || _applied.TryGetValue(snapshot, out _)) return;
        _applied.Add(snapshot, snapshot);
        var old = _byWindow.GetValueOrDefault(snapshot.WindowKey);
        var next = new Dictionary<string, ImageSource>();
        foreach (var tab in snapshot.Tabs)
        {
            if (tab.Icon is { } icon)
            {
                next[tab.Title] = _images.GetValue(icon, ToImage);
                Remember(tab.Title, icon);
            }
            else if (!next.ContainsKey(tab.Title) && old?.GetValueOrDefault(tab.Title) is { } kept) next[tab.Title] = kept;
        }
        _byWindow[snapshot.WindowKey] = next;
    }

    public ImageSource? Get(WindowKey key, string title) =>
        _byWindow.GetValueOrDefault(key)?.GetValueOrDefault(title)
        ?? (_recent.TryGetValue(title, out var node) ? _images.GetValue(node.Value.Icon, ToImage) : null);

    /// <summary>True when <paramref name="title"/> has an icon captured from this window (not only the title fallback).</summary>
    public bool IsCaptured(WindowKey key, string title) => _byWindow.GetValueOrDefault(key)?.ContainsKey(title) == true;

    public void Remove(WindowKey key) => _byWindow.Remove(key);
    public void Clear() { _byWindow.Clear(); _recent.Clear(); _lru.Clear(); }

    private void Remember(string title, TabIcon icon)
    {
        if (_recent.TryGetValue(title, out var node))
        {
            if (!ReferenceEquals(_lru.First, node)) { _lru.Remove(node); _lru.AddFirst(node); }
            if (SameIcon(node.Value.Icon, icon)) return;
            node.Value = (title, icon);
        }
        else
        {
            _recent[title] = _lru.AddFirst((title, icon));
            while (_lru.Count > MaxRecent) { _recent.Remove(_lru.Last!.Value.Title); _lru.RemoveLast(); }
        }
        IsDirty = true;
    }

    private static bool SameIcon(TabIcon a, TabIcon b) =>
        ReferenceEquals(a, b) || (a.Width == b.Width && a.Height == b.Height && a.Bgra.AsSpan().SequenceEqual(b.Bgra));

    private sealed record Saved(string Title, int Width, int Height, byte[] Bgra);

    /// <summary>Loads the persisted title fallback. Never throws: a missing or corrupt file just means "no icons yet".</summary>
    public void Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            var items = JsonSerializer.Deserialize<List<Saved>>(File.ReadAllText(path)) ?? new();
            // File is most-recent first; add in reverse so the order is kept.
            for (int i = Math.Min(items.Count, MaxRecent) - 1; i >= 0; i--)
            {
                var s = items[i];
                if (s.Title is null || s.Bgra is null || s.Width <= 0 || s.Height <= 0 || s.Bgra.Length != s.Width * s.Height * 4) continue;
                Remember(s.Title, new TabIcon(s.Width, s.Height, s.Bgra));
            }
            IsDirty = false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"favicon cache read failed ({path}): {ex.Message}");
        }
    }

    /// <summary>Writes the title fallback (most recent first). Never throws.</summary>
    public void Save(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var items = _lru.Select(e => new Saved(e.Title, e.Icon.Width, e.Icon.Height, e.Icon.Bgra)).ToList();
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(items));
            File.Move(tmp, path, overwrite: true);
            IsDirty = false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"favicon cache write failed ({path}): {ex.Message}");
        }
    }

    public static ImageSource ToImage(TabIcon icon)
    {
        var bmp = BitmapSource.Create(icon.Width, icon.Height, 96, 96, PixelFormats.Bgra32, null, icon.Bgra, icon.Width * 4);
        bmp.Freeze();
        return bmp;
    }
}
