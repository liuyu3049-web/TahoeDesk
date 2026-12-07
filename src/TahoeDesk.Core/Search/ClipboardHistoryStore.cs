using System;
using System.Collections.Generic;
using System.Linq;

namespace TahoeDesk.Core.Search;

public enum ClipboardEntryKind
{
    Text,
    Link,
    Image
}

public sealed record ClipboardEntry(
    string Id,
    ClipboardEntryKind Kind,
    string PreviewTitle,
    string? FullText,
    byte[]? ImagePngBytes,
    int ImageWidth,
    int ImageHeight,
    DateTimeOffset CapturedAt);

/// <summary>
/// Thread-safe MRU clipboard history ring buffer (Tahoe 26 Spotlight Clipboard History).
/// </summary>
public sealed class ClipboardHistoryStore
{
    private readonly object _gate = new();
    private readonly List<ClipboardEntry> _items = [];
    private readonly int _maxItems;
    private readonly int _maxImages;

    public ClipboardHistoryStore(int maxItems = 50, int maxImages = 10)
    {
        _maxItems = Math.Max(5, maxItems);
        _maxImages = Math.Max(1, maxImages);
    }

    public event Action? Changed;

    public ClipboardEntry? AddText(string text, DateTimeOffset? timestamp = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string normalized = text.Length > 20000 ? text[..20000] : text;
        string singleLine = normalized.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();
        if (singleLine.Length == 0) return null;

        string preview = singleLine.Length > 72 ? singleLine[..72] + "…" : singleLine;
        var kind = (singleLine.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || singleLine.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            ? ClipboardEntryKind.Link
            : ClipboardEntryKind.Text;

        var entry = new ClipboardEntry(
            Id: $"clip:{Guid.NewGuid():N}",
            Kind: kind,
            PreviewTitle: preview,
            FullText: normalized,
            ImagePngBytes: null,
            ImageWidth: 0,
            ImageHeight: 0,
            CapturedAt: timestamp ?? DateTimeOffset.Now);

        lock (_gate)
        {
            _items.RemoveAll(e => e.Kind != ClipboardEntryKind.Image && string.Equals(e.FullText, normalized, StringComparison.Ordinal));
            _items.Insert(0, entry);

            // Cap retained screenshot PNG blobs so heavy screenshot workflows never bloat RAM
            int imgCount = 0;
            for (int i = 0; i < _items.Count; i++)
            {
                if (_items[i].Kind == ClipboardEntryKind.Image)
                {
                    imgCount++;
                    if (imgCount > _maxImages)
                    {
                        _items.RemoveAt(i);
                        i--;
                    }
                }
            }

            if (_items.Count > _maxItems)
            {
                _items.RemoveRange(_maxItems, _items.Count - _maxItems);
            }
        }

        Changed?.Invoke();
        return entry;
    }

    public ClipboardEntry? AddImage(byte[] pngBytes, int width, int height, DateTimeOffset? timestamp = null)
    {
        if (pngBytes is null || pngBytes.Length == 0) return null;

        var entry = new ClipboardEntry(
            Id: $"clip:{Guid.NewGuid():N}",
            Kind: ClipboardEntryKind.Image,
            PreviewTitle: $"剪贴板图片 ({width} × {height})",
            FullText: null,
            ImagePngBytes: pngBytes,
            ImageWidth: width,
            ImageHeight: height,
            CapturedAt: timestamp ?? DateTimeOffset.Now);

        lock (_gate)
        {
            // Deduplicate identical consecutive image bytes
            if (_items.Count > 0 && _items[0].Kind == ClipboardEntryKind.Image
                && _items[0].ImagePngBytes is { } prev && prev.AsSpan().SequenceEqual(pngBytes))
            {
                return _items[0];
            }

            _items.Insert(0, entry);

            // Cap retained screenshot PNG blobs so heavy screenshot workflows never bloat RAM
            int imgCount = 0;
            for (int i = 0; i < _items.Count; i++)
            {
                if (_items[i].Kind == ClipboardEntryKind.Image)
                {
                    imgCount++;
                    if (imgCount > _maxImages)
                    {
                        _items.RemoveAt(i);
                        i--;
                    }
                }
            }

            if (_items.Count > _maxItems)
            {
                _items.RemoveRange(_maxItems, _items.Count - _maxItems);
            }
        }

        Changed?.Invoke();
        return entry;
    }

    public IReadOnlyList<ClipboardEntry> GetSnapshot()
    {
        lock (_gate)
        {
            return _items.ToList();
        }
    }

    public ClipboardEntry? FindById(string id)
    {
        lock (_gate)
        {
            return _items.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.Ordinal));
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _items.Clear();
        }
        Changed?.Invoke();
    }
}
