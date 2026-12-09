using System;
using System.Collections.Concurrent;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TahoeDesk.Core.Discovery;

namespace TahoeDesk.UI.Glass;

public sealed record CachedIconEntry(BitmapSource Bitmap, bool HasTransparentCorners);

/// <summary>
/// Single app-wide bounded cache of frozen WPF BitmapSource icons (plus corner-shape metadata) shared across
/// Dock (all monitors), Launchpad, Spotlight, and Folder Stack popups.
/// Supports both Win32/UWP shell icon extraction AND direct high-res custom image files (.png/.jpg/.ico/.bmp/.webp).
/// </summary>
public static class SharedIconCache
{
    private const int MaxCachedIcons = 96;
    private static readonly ConcurrentDictionary<string, CachedIconEntry?> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, bool> HasEmbeddedIconCache = new(StringComparer.OrdinalIgnoreCase);

    public static bool TryGetCached(string path, int sizePx, out BitmapSource? bitmap)
    {
        if (Cache.TryGetValue(MakeKey(path, sizePx), out var entry)
            || Cache.TryGetValue($"win|{sizePx}|{path}", out entry))
        {
            bitmap = entry?.Bitmap;
            return true;
        }
        bitmap = null;
        return false;
    }

    public static void Invalidate(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        HasEmbeddedIconCache.TryRemove(path, out _);
        foreach (string key in Cache.Keys)
        {
            if (key.EndsWith($"|{path}", StringComparison.OrdinalIgnoreCase))
            {
                Cache.TryRemove(key, out _);
            }
        }
    }

    public static BitmapSource? GetOrExtract(string? path, int sizePx = 96)
        => GetOrExtractWithShape(path, sizePx)?.Bitmap;

    /// <summary>
    /// Extracts the best available icon for a running/pinned app:
    /// prefers live window HICON when a local .exe embeds zero Win32 icons (avoiding the generic white default box),
    /// otherwise uses standard Shell/UWP extraction and falls back to live window HICON if needed.
    /// </summary>
    public static CachedIconEntry? GetOrExtractForWindow(string? path, nint fallbackHwnd, int sizePx = 96)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return fallbackHwnd != 0 ? CreateEntryFromRaw(IconExtractor.ExtractWindowIconRaw(fallbackHwnd, sizePx)) : null;
        }

        // Check caches FIRST before ever touching disk via ExtractIconExW!
        string winKey = $"win|{sizePx}|{path}";
        if (Cache.TryGetValue(winKey, out var cachedWin) && cachedWin is not null)
        {
            return cachedWin;
        }

        string stdKey = MakeKey(path, sizePx);
        if (Cache.TryGetValue(stdKey, out var cachedStd) && cachedStd is not null)
        {
            return cachedStd;
        }

        if (fallbackHwnd != 0)
        {
            bool hasEmbedded = HasEmbeddedIconCache.GetOrAdd(path, static p => IconExtractor.HasEmbeddedExeIcon(p));
            if (!hasEmbedded)
            {
                var liveEntry = CreateEntryFromRaw(IconExtractor.ExtractWindowIconRaw(fallbackHwnd, sizePx));
                if (liveEntry is not null)
                {
                    Cache[winKey] = liveEntry;
                    return liveEntry;
                }
            }
        }

        var entry = GetOrExtractWithShape(path, sizePx);
        if (entry is not null) return entry;

        if (fallbackHwnd != 0)
        {
            var liveFallback = CreateEntryFromRaw(IconExtractor.ExtractWindowIconRaw(fallbackHwnd, sizePx));
            if (liveFallback is not null)
            {
                Cache[stdKey] = liveFallback;
                return liveFallback;
            }
        }

        return null;
    }

    public static CachedIconEntry? GetOrExtractWithShape(string? path, int sizePx = 96)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;

        string key = MakeKey(path, sizePx);
        if (Cache.TryGetValue(key, out var existing))
        {
            return existing;
        }

        if (Cache.Count >= MaxCachedIcons)
        {
            // Evict only ~25% of entries to avoid a sudden re-extraction stutter across all visible icons
            int toRemove = MaxCachedIcons / 4;
            foreach (string oldKey in Cache.Keys)
            {
                if (toRemove-- <= 0) break;
                Cache.TryRemove(oldKey, out _);
            }
        }

        CachedIconEntry? entry = IsDirectImageFile(path)
            ? TryLoadDirectImage(path, sizePx)
            : TryExtractShellIcon(path, sizePx);

        Cache[key] = entry;
        return entry;
    }

    private static bool IsDirectImageFile(string path)
    {
        if (!File.Exists(path)) return false;
        string ext = Path.GetExtension(path);
        return ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".ico", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase);
    }

    private static CachedIconEntry? TryLoadDirectImage(string path, int sizePx)
    {
        try
        {
            byte[] bytes;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                bytes = new byte[fs.Length];
                fs.ReadExactly(bytes);
            }

            using var ms = new MemoryStream(bytes, writable: false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.StreamSource = ms;
            bmp.DecodePixelWidth = Math.Max(96, sizePx);
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();
            return new CachedIconEntry(bmp, HasTransparentCorners: false);
        }
        catch
        {
            return null;
        }
    }

    private static CachedIconEntry? TryExtractShellIcon(string path, int sizePx)
        => CreateEntryFromRaw(IconExtractor.ExtractRaw(path, sizePx));

    private static CachedIconEntry? CreateEntryFromRaw(RawIconBitmap? raw)
    {
        if (raw is null) return null;

        bool transparentCorners = IconShapeAnalyzer.HasTransparentCorners(raw);
        var bmp = BitmapSource.Create(
            raw.Width, raw.Height, 96, 96,
            PixelFormats.Bgra32, null, raw.BgraPixels, raw.Width * 4);
        bmp.Freeze();
        return new CachedIconEntry(bmp, transparentCorners);
    }

    private static string MakeKey(string path, int sizePx) => $"{sizePx}|{path}";
}
