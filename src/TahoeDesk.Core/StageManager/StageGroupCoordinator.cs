using System;
using System.Collections.Generic;
using System.Linq;
using TahoeDesk.Core.Discovery;
using TahoeDesk.Core.Shell;

namespace TahoeDesk.Core.StageManager;

public sealed record StageWindowEntry(
    nint Hwnd,
    string AppKey,
    string Title,
    string ExecutablePath,
    ScreenRect Bounds,
    bool IsMinimized = false);

public sealed record StageGroup(
    string GroupId,
    IReadOnlyList<StageWindowEntry> Windows,
    long LastUsedSeq);

/// <summary>
/// Pure, deterministic Stage Manager grouping, MRU ordering, Shift-merge, drag-to-group,
/// scroll pagination, and non-destructive overlap-avoidance geometry calculator.
/// </summary>
public sealed class StageGroupCoordinator
{
    public const int MaxVisibleGroups = 6;
    public const int MaxStackedWindowsPerGroup = 3;

    private readonly Dictionary<nint, string> _windowToGroup = new();
    private readonly Dictionary<string, long> _groupSeq = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<nint> _parkedHwnds = [];
    private readonly HashSet<string> _activeStageGroups = new(StringComparer.OrdinalIgnoreCase);
    private long _seqCounter;
    private int _scrollOffset;

    public int ScrollOffset => _scrollOffset;
    public IReadOnlyCollection<nint> ParkedHwnds => _parkedHwnds;
    public IReadOnlyCollection<string> ActiveStageGroupIds => _activeStageGroups;

    public void Reset()
    {
        _windowToGroup.Clear();
        _groupSeq.Clear();
        _parkedHwnds.Clear();
        _activeStageGroups.Clear();
        _scrollOffset = 0;
    }

    public string GetOrAssignGroupId(StageWindowEntry win)
    {
        if (_windowToGroup.TryGetValue(win.Hwnd, out string? existing))
        {
            return existing;
        }
        // Each new window starts in its own group unless explicitly merged via Shift+Click or drag-to-group
        string id = $"{win.AppKey}#{win.Hwnd}";
        _windowToGroup[win.Hwnd] = id;
        _groupSeq[id] = ++_seqCounter;
        return id;
    }

    /// <summary>
    /// Merges <paramref name="sourceHwnd"/> into <paramref name="targetGroupId"/> (drag-to-group).
    /// </summary>
    public bool MergeWindowIntoGroup(nint sourceHwnd, string targetGroupId)
    {
        if (sourceHwnd == 0 || string.IsNullOrWhiteSpace(targetGroupId)) return false;
        if (_windowToGroup.TryGetValue(sourceHwnd, out string? oldGroup)
            && string.Equals(oldGroup, targetGroupId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        _windowToGroup[sourceHwnd] = targetGroupId;
        _groupSeq[targetGroupId] = ++_seqCounter;
        return true;
    }

    public void MarkParked(nint hwnd)
    {
        if (hwnd != 0) _parkedHwnds.Add(hwnd);
    }

    public void MarkUnparked(nint hwnd)
    {
        _parkedHwnds.Remove(hwnd);
    }

    /// <summary>
    /// Selects a group to become the active stage (or adds it to the stage when <paramref name="addToCurrentStage"/> is true).
    /// Returns the windows to restore/activate and the windows to park (minimize) into the strip.
    /// </summary>
    public (IReadOnlyList<nint> ToActivate, IReadOnlyList<nint> ToPark) SwitchToGroup(
        string targetGroupId,
        IReadOnlyList<StageWindowEntry> allWindows,
        bool addToCurrentStage)
    {
        var liveHwnds = allWindows.Select(w => w.Hwnd).ToHashSet();
        PruneDeadWindows(liveHwnds);

        foreach (var w in allWindows) GetOrAssignGroupId(w);

        var targetWindows = allWindows
            .Where(w => string.Equals(_windowToGroup[w.Hwnd], targetGroupId, StringComparison.OrdinalIgnoreCase))
            .Select(w => w.Hwnd)
            .ToList();

        var toPark = new List<nint>();
        if (!addToCurrentStage)
        {
            foreach (var w in allWindows)
            {
                string gid = _windowToGroup[w.Hwnd];
                if (!string.Equals(gid, targetGroupId, StringComparison.OrdinalIgnoreCase) && !_parkedHwnds.Contains(w.Hwnd))
                {
                    toPark.Add(w.Hwnd);
                    _parkedHwnds.Add(w.Hwnd);
                }
            }
            _activeStageGroups.Clear();
        }

        _activeStageGroups.Add(targetGroupId);
        _groupSeq[targetGroupId] = ++_seqCounter;
        foreach (var h in targetWindows) _parkedHwnds.Remove(h);

        return (targetWindows, toPark);
    }

    /// <summary>
    /// Builds the ordered strip groups (excluding groups currently active on the foreground stage).
    /// </summary>
    public (IReadOnlyList<StageGroup> VisibleGroups, int TotalGroups, bool HasMoreAbove, bool HasMoreBelow) BuildStrip(
        IReadOnlyList<StageWindowEntry> allWindows,
        nint foregroundHwnd,
        int capacity = MaxVisibleGroups)
    {
        var liveHwnds = allWindows.Select(w => w.Hwnd).ToHashSet();
        PruneDeadWindows(liveHwnds);

        foreach (var w in allWindows)
        {
            GetOrAssignGroupId(w);
            if (w.IsMinimized)
            {
                // Manually minimized windows (e.g. clicking '_' on WeChat) immediately enter the Stage Manager strip!
                _parkedHwnds.Add(w.Hwnd);
            }
        }

        // Remove any group from active stage if ALL of its windows are currently minimized
        foreach (var grp in allWindows.GroupBy(w => _windowToGroup[w.Hwnd], StringComparer.OrdinalIgnoreCase))
        {
            if (grp.All(w => w.IsMinimized))
            {
                _activeStageGroups.Remove(grp.Key);
            }
        }

        string? fgGroup = foregroundHwnd != 0 && _windowToGroup.TryGetValue(foregroundHwnd, out var g) ? g : null;
        if (fgGroup is not null && allWindows.Any(w => w.Hwnd == foregroundHwnd && !w.IsMinimized))
        {
            _activeStageGroups.Add(fgGroup);
            _parkedHwnds.Remove(foregroundHwnd);
        }

        var grouped = allWindows
            .GroupBy(w => _windowToGroup[w.Hwnd], StringComparer.OrdinalIgnoreCase)
            .Where(grp => !_activeStageGroups.Contains(grp.Key) || grp.All(w => w.IsMinimized || _parkedHwnds.Contains(w.Hwnd)))
            .Select(grp => new StageGroup(
                grp.Key,
                grp.Take(MaxStackedWindowsPerGroup).ToList(),
                _groupSeq.TryGetValue(grp.Key, out long seq) ? seq : 0))
            .OrderByDescending(grp => grp.LastUsedSeq)
            .ToList();

        int cap = Math.Clamp(capacity, 1, MaxVisibleGroups);
        int total = grouped.Count;
        int maxOffset = Math.Max(0, total - cap);
        _scrollOffset = Math.Clamp(_scrollOffset, 0, maxOffset);

        var visible = grouped.Skip(_scrollOffset).Take(cap).ToList();
        return (visible, total, _scrollOffset > 0, _scrollOffset + visible.Count < total);
    }

    public void StepScroll(int delta, int totalGroups, int capacity = MaxVisibleGroups)
    {
        int cap = Math.Clamp(capacity, 1, MaxVisibleGroups);
        int maxOffset = Math.Max(0, totalGroups - cap);
        if (maxOffset == 0)
        {
            _scrollOffset = 0;
            return;
        }
        _scrollOffset = Math.Clamp(_scrollOffset + (delta > 0 ? -1 : 1), 0, maxOffset);
    }

    /// <summary>
    /// Computes a non-destructive nudge rectangle so a newly activated stage window
    /// sits cleanly beside the Stage Manager strip without modifying Windows' global work area.
    /// Returns null if the window does not overlap the strip or is too wide to move cleanly.
    /// </summary>
    public static ScreenRect? ComputeBesideRect(ScreenRect windowFrame, ScreenRect stripZone, ScreenRect workArea, bool stripOnRight)
    {
        bool overlaps = windowFrame.Left < stripZone.Right
            && windowFrame.Right > stripZone.Left
            && windowFrame.Top < stripZone.Bottom
            && windowFrame.Bottom > stripZone.Top;
        if (!overlaps) return null;

        int w = windowFrame.Width;
        int h = windowFrame.Height;
        int gap = 12;

        if (!stripOnRight)
        {
            int targetLeft = stripZone.Right + gap;
            int availW = workArea.Right - targetLeft - 8;
            if (availW < 360) return null;
            int newW = Math.Min(w, availW);
            return new ScreenRect(targetLeft, windowFrame.Top, targetLeft + newW, windowFrame.Top + h);
        }
        else
        {
            int targetRight = stripZone.Left - gap;
            int availW = targetRight - workArea.Left - 8;
            if (availW < 360) return null;
            int newW = Math.Min(w, availW);
            return new ScreenRect(targetRight - newW, windowFrame.Top, targetRight, windowFrame.Top + h);
        }
    }

    private void PruneDeadWindows(HashSet<nint> liveHwnds)
    {
        var dead = _windowToGroup.Keys.Where(h => !liveHwnds.Contains(h)).ToList();
        foreach (var h in dead)
        {
            _windowToGroup.Remove(h);
            _parkedHwnds.Remove(h);
        }
        var activeGroupIds = _windowToGroup.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
        _activeStageGroups.RemoveWhere(id => !activeGroupIds.Contains(id));
    }
}
