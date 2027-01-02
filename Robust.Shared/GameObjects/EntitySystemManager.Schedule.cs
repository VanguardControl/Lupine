using System;
using System.Collections.Generic;

namespace Robust.Shared.GameObjects;

public sealed partial class EntitySystemManager
{
    // Lupine: systems that only check timers can update every few ticks. They get the time of the ticks in between all at
    // once, and those with the same interval take turns. Only the server turns this on, so a client's systems always
    // update every tick.

    private readonly Dictionary<Type, uint> _intervals = new();
    private bool _scheduleEnabled;
    private uint _scheduleTick;

    /// <summary>Lupine: whether intervals count. Off, every system updates every tick.</summary>
    internal bool ScheduleEnabled
    {
        get => _scheduleEnabled;
        set
        {
            if (_scheduleEnabled == value)
                return;

            _scheduleEnabled = value;
            ApplySchedule();
        }
    }

    /// <summary>Lupine: how many ticks there are from one update of this system to the next while the schedule is on.</summary>
    internal int GetInterval(Type system) => (int) _intervals.GetValueOrDefault(system, 1u);

    /// <summary>
    /// Lupine: has a system update once every <paramref name="ticks"/> ticks while the schedule is on. May be called while
    /// systems initialize.
    /// </summary>
    internal void SetInterval(Type system, int ticks)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(ticks, 1);
        if (GetInterval(system) == ticks)
            return;

        _intervals[system] = (uint) ticks;
        if (!_initialized)
            return;

        CheckUpdates(system);
        ApplySchedule();
    }

    /// <summary>Applies the intervals that were set before the update order was known.</summary>
    private void InitializeSchedule()
    {
        foreach (var system in _intervals.Keys)
        {
            CheckUpdates(system);
        }

        ApplySchedule();
    }

    private void ClearSchedule()
    {
        _intervals.Clear();
        _scheduleEnabled = false;
        _scheduleTick = 0;
    }

    private void CheckUpdates(Type system)
    {
        if (!Array.Exists(_updateOrder, reg => reg.System.GetType() == system))
            _sawmill.Error($"{system} was given an update interval, but no system of exactly that type updates.");
    }

    /// <summary>Gives each system with an interval its turn. One whose interval or turn changes updates in the next tick.</summary>
    private void ApplySchedule()
    {
        if (_intervals.Count == 0)
            return;

        var turns = new Dictionary<uint, uint>();
        foreach (ref var reg in _updateOrder.AsSpan())
        {
            if (!_intervals.TryGetValue(reg.System.GetType(), out var every))
                continue;

            if (!_scheduleEnabled)
                every = 1;

            var count = turns.GetValueOrDefault(every);
            turns[every] = count + 1;
            var turn = count % every;
            if (reg.Every == every && reg.Turn == turn)
                continue;

            reg.Every = every;
            reg.Turn = turn;
            reg.Next = 0;
        }
    }

    /// <summary>Whether a system with an interval updates this tick, and if so with how much time.</summary>
    private static bool TakeTurn(ref UpdateReg reg, uint tick, ref float frameTime)
    {
        reg.Owed += frameTime;
        if (tick < reg.Next)
            return false;

        frameTime = reg.Owed;
        reg.Owed = 0f;
        // The first tick after this one with tick % Every == Turn.
        reg.Next = tick + reg.Every - (tick + reg.Every - reg.Turn) % reg.Every;
        return true;
    }
}
