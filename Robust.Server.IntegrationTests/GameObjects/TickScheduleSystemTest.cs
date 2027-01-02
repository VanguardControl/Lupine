using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Server.GameObjects;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Reflection;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Server.GameObjects;

/// <summary>
/// Lupine: an interval that content gives a system counts while sys.system_schedule is on, and only on the server.
/// </summary>
[TestFixture]
[TestOf(typeof(TickScheduleSystem))]
public sealed partial class TickScheduleSystemTest : RobustIntegrationTest
{
    [Test]
    public async Task IntervalCountsWhileTheSwitchIsOn()
    {
        var serverOptions = new ServerIntegrationOptions();
        serverOptions.BeforeStart += () =>
        {
            var systems = IoCManager.Resolve<IEntitySystemManager>();
            systems.LoadExtraSystemType<CountingTestSystem>();
            systems.LoadExtraSystemType<SettingTestSystem>();
        };
        var clientOptions = new ClientIntegrationOptions();
        clientOptions.BeforeStart += () => IoCManager.Resolve<IEntitySystemManager>().LoadExtraSystemType<CountingTestSystem>();
        await using var pair = await StartConnectedPair(serverOptions, clientOptions);
        var (client, server) = pair;
        await RunTicksSync(server, client, 10);

        // A client only ticks once it gets states.
        await server.WaitPost(() => server.PlayerMan.JoinGame(server.PlayerMan.Sessions.First()));
        await RunTicksSync(server, client, 10);

        var schedule = server.System<TickScheduleSystem>();
        var onServer = server.System<CountingTestSystem>();
        var onClient = client.System<CountingTestSystem>();
        var config = server.ResolveDependency<IConfigurationManager>();
        var tickTime = (float) server.ResolveDependency<IGameTiming>().TickPeriod.TotalSeconds;

        // Off, as it is until an admin turns it on.
        Assert.That(schedule.Enabled, Is.False);
        Assert.That(schedule.GetInterval(typeof(CountingTestSystem)), Is.EqualTo(4));
        await Count(serverUpdates: 20);

        // Right after the change it updates once out of turn.
        await server.WaitPost(() => config.SetCVar(CVars.SysSystemSchedule, true));
        await RunTicksSync(server, client, 5);
        Assert.That(schedule.Enabled, Is.True);
        await Count(serverUpdates: 5);

        await server.WaitPost(() => config.SetCVar(CVars.SysSystemSchedule, false));
        await RunTicksSync(server, client, 1);
        await Count(serverUpdates: 20);
        return;

        async Task Count(int serverUpdates)
        {
            onServer.Reset();
            onClient.Reset();
            await RunTicksSync(server, client, 20);
            Assert.That(onServer.Updates, Is.EqualTo(serverUpdates));
            Assert.That(onServer.Time, Is.EqualTo(20 * tickTime).Within(0.001f));
            Assert.That(onClient.Updates, Is.GreaterThanOrEqualTo(20));
        }
    }

    [Reflect(false)]
    public sealed class CountingTestSystem : EntitySystem
    {
        public int Updates;
        public float Time;

        public override void Initialize()
        {
            base.Initialize();
            UpdatesOutsidePrediction = true;
        }

        public override void Update(float frameTime)
        {
            Updates++;
            Time += frameTime;
        }

        public void Reset()
        {
            Updates = 0;
            Time = 0f;
        }
    }

    /// <summary>Sets the interval as content does, while the systems initialize.</summary>
    [Reflect(false)]
    public sealed partial class SettingTestSystem : EntitySystem
    {
        [Dependency] private TickScheduleSystem _schedule = default!;

        public override void Initialize()
        {
            base.Initialize();
            _schedule.SetInterval(typeof(CountingTestSystem), 4);
        }
    }
}
