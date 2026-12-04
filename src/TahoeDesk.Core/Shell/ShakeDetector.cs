using System;

namespace TahoeDesk.Core.Shell;

/// <summary>
/// Pure O(1) horizontal mouse-shake detector for Dropover/Yoink-style "shake while dragging to summon File Shelf".
/// </summary>
public sealed class ShakeDetector
{
    private const int MinStepPx = 28;
    private const long WindowMs = 450;
    private const long CooldownMs = 1200;
    private const int RequiredReversals = 3;

    private bool _dragging;
    private int _anchorX;
    private int _lastDirection; // -1 left, +1 right, 0 none
    private int _reversalCount;
    private long _firstReversalMs;
    private long _lastTriggerMs = -CooldownMs;

    public void OnDragStart(int x, long nowMs)
    {
        _dragging = true;
        _anchorX = x;
        _lastDirection = 0;
        _reversalCount = 0;
        _firstReversalMs = 0;
    }

    public void OnDragEnd()
    {
        _dragging = false;
        _lastDirection = 0;
        _reversalCount = 0;
        _firstReversalMs = 0;
    }

    public bool OnMove(int x, long nowMs)
    {
        if (!_dragging) return false;
        if ((nowMs - _lastTriggerMs) < CooldownMs) return false;

        int dx = x - _anchorX;
        if (Math.Abs(dx) < MinStepPx) return false;

        int dir = dx > 0 ? 1 : -1;
        _anchorX = x;

        if (_lastDirection != 0 && dir != _lastDirection)
        {
            if (_reversalCount == 0 || (nowMs - _firstReversalMs) > WindowMs)
            {
                _reversalCount = 1;
                _firstReversalMs = nowMs;
            }
            else
            {
                _reversalCount++;
            }

            _lastDirection = dir;

            if (_reversalCount >= RequiredReversals && (nowMs - _firstReversalMs) <= WindowMs)
            {
                _lastTriggerMs = nowMs;
                _reversalCount = 0;
                _firstReversalMs = 0;
                return true;
            }
        }
        else
        {
            _lastDirection = dir;
        }

        return false;
    }
}
