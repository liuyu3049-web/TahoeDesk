using System;
using System.Collections.Generic;

namespace TahoeDesk.Core.Notifications;

/// <summary>
/// Thread-safe per-app cooldown tracker that prevents blinking tray icons (WeChat, WeCom/中建通, QQ, etc.)
/// from spamming repeated top-right notification banners while ensuring genuine new messages pop promptly.
/// </summary>
public sealed class NotificationCooldownTracker
{
    private readonly long _cooldownMs;
    private readonly object _gate = new();
    private readonly Dictionary<string, long> _lastShownTicks = new(StringComparer.OrdinalIgnoreCase);

    public NotificationCooldownTracker(long cooldownMs = 8000)
    {
        _cooldownMs = Math.Max(500, cooldownMs);
    }

    public bool TryAcquire(string appKey, long nowTicksMs)
    {
        if (string.IsNullOrWhiteSpace(appKey)) return false;
        string norm = appKey.Trim();

        lock (_gate)
        {
            if (_lastShownTicks.TryGetValue(norm, out long prev) && (nowTicksMs - prev) < _cooldownMs)
            {
                return false;
            }

            _lastShownTicks[norm] = nowTicksMs;
            return true;
        }
    }

    public void Reset(string appKey)
    {
        if (string.IsNullOrWhiteSpace(appKey)) return;
        lock (_gate)
        {
            _lastShownTicks.Remove(appKey.Trim());
        }
    }

    public static string FormatMessageSubtitle(string appName, string? trayTooltip)
    {
        string tip = (trayTooltip ?? string.Empty).Replace("\r", " ").Replace("\n", " · ").Trim();
        while (tip.Contains("  ", StringComparison.Ordinal))
        {
            tip = tip.Replace("  ", " ", StringComparison.Ordinal);
        }

        if (string.IsNullOrWhiteSpace(tip)
            || string.Equals(tip, appName, StringComparison.OrdinalIgnoreCase))
        {
            return "收到新消息 · 点击查看";
        }

        return tip.Length > 42 ? tip[..41] + "…" : tip;
    }
}
