using System;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;

namespace Robust.Server.GameObjects;

/// <summary>
/// Lupine: updates systems that only check timers every few ticks instead of every tick, each with the time that went by
/// since its last update. Systems with the same interval take turns. Nothing changes until
/// <see cref="CVars.SysSystemSchedule"/> is on.
/// </summary>
public sealed partial class TickScheduleSystem : EntitySystem
{
    [Dependency] private IConfigurationManager _configuration = default!;

    // Not kept in a field from Initialize: a system that initializes earlier may already set its interval.
    private EntitySystemManager Systems => (EntitySystemManager) EntityManager.EntitySysManager;

    /// <summary>Whether intervals count at the moment.</summary>
    public bool Enabled => Systems.ScheduleEnabled;

    public override void Initialize()
    {
        base.Initialize();
        Subs.CVar(_configuration, CVars.SysSystemSchedule, value => Systems.ScheduleEnabled = value, true);
    }

    /// <summary>
    /// Has a system update once every <paramref name="ticks"/> ticks, or every tick for 1. May be called while systems
    /// initialize, and again at any time: no time is lost.
    /// </summary>
    /// <param name="system">The exact type of the system, not one it derives from.</param>
    /// <param name="ticks">At least 1.</param>
    public void SetInterval(Type system, int ticks) => Systems.SetInterval(system, ticks);

    /// <summary>How many ticks there are from one update of a system to the next while the schedule is on.</summary>
    public int GetInterval(Type system) => Systems.GetInterval(system);
}
