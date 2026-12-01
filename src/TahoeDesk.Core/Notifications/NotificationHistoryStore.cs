using System;
using System.Collections.Generic;
using System.Linq;

namespace TahoeDesk.Core.Notifications;

public sealed record NotificationHistoryItem(
    long Id,
    string AppName,
    string Body,
    string? ExePath,
    nint TargetHwnd,
    string PrimaryId,
    DateTimeOffset Timestamp);

/// <summary>
/// Thread-safe bounded ring store for the macOS Notification Center side drawer.
/// Retains the most recent notifications (WPN Toasts + IM flash alerts) with deduplication,
/// single-item dismissal, and clear-all support.
/// </summary>
public sealed class NotificationHistoryStore
{
    private readonly object _gate = new();
    private readonly List<NotificationHistoryItem> _items = [];
    private readonly int _maxItems;
    private long _nextId = 1;

    public NotificationHistoryStore(int maxItems = 40)
    {
        _maxItems = Math.Clamp(maxItems, 5, 200);
    }

    public event Action? Changed;

    public int Count
    {
        get { lock (_gate) return _items.Count; }
    }

    public NotificationHistoryItem Add(
        string appName,
        string body,
        string? exePath = null,
        nint targetHwnd = 0,
        string primaryId = "",
        DateTimeOffset? timestamp = null)
    {
        string cleanApp = string.IsNullOrWhiteSpace(appName) ? "系统通知" : appName.Trim();
        string cleanBody = string.IsNullOrWhiteSpace(body) ? "收到新通知" : body.Trim();
        var ts = timestamp ?? DateTimeOffset.Now;

        NotificationHistoryItem created;
        lock (_gate)
        {
            // Collapse immediate duplicate from same app+body within 10 seconds
            var dup = _items.FirstOrDefault(x =>
                string.Equals(x.AppName, cleanApp, StringComparison.OrdinalIgnoreCase)
                && string.Equals(x.Body, cleanBody, StringComparison.OrdinalIgnoreCase)
                && Math.Abs((ts - x.Timestamp).TotalSeconds) <= 10);
            if (dup is not null)
            {
                return dup;
            }

            created = new NotificationHistoryItem(_nextId++, cleanApp, cleanBody, exePath, targetHwnd, primaryId, ts);
            _items.Insert(0, created);
            if (_items.Count > _maxItems)
            {
                _items.RemoveRange(_maxItems, _items.Count - _maxItems);
            }
        }

        Changed?.Invoke();
        return created;
    }

    public bool Dismiss(long id)
    {
        bool removed;
        lock (_gate)
        {
            int idx = _items.FindIndex(x => x.Id == id);
            if (idx < 0) return false;
            _items.RemoveAt(idx);
            removed = true;
        }
        if (removed) Changed?.Invoke();
        return removed;
    }

    public void ClearAll()
    {
        bool hadAny;
        lock (_gate)
        {
            hadAny = _items.Count > 0;
            _items.Clear();
        }
        if (hadAny) Changed?.Invoke();
    }

    public IReadOnlyList<NotificationHistoryItem> GetSnapshot()
    {
        lock (_gate)
        {
            return _items.ToList();
        }
    }

    public static string FormatRelativeTime(DateTimeOffset timestamp, DateTimeOffset now)
    {
        var diff = now - timestamp;
        if (diff.TotalSeconds < 60) return "刚刚";
        if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes} 分钟前";
        if (diff.TotalHours < 24 && timestamp.Date == now.Date) return timestamp.ToLocalTime().ToString("HH:mm");
        return timestamp.ToLocalTime().ToString("MM/dd HH:mm");
    }
}
