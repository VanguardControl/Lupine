using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Server;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Map;
using Robust.Shared.Player;
using Robust.Shared.Reflection;

namespace Robust.UnitTesting.Server.GameStates;

/// <summary>
/// Lupine: the per-session PVS metrics count every phase for a connected player, async jobs included. Metrics are
/// process-wide and other tests run alongside, so this only checks that each one moved.
/// </summary>
public sealed class PvsSessionMetricsTest : RobustIntegrationTest
{
    private static readonly string[] Phases = { "build", "serialize", "ack", "leave", "send" };
    private static readonly string[] Kinds = { "in_view", "states", "acked", "leave_walked" };

    [Test]
    public async Task PhasesAndCountsMoveForAConnectedPlayer()
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;

        var sEntMan = server.ResolveDependency<IEntityManager>();
        var confMan = server.ResolveDependency<IConfigurationManager>();
        var sPlayerMan = server.ResolveDependency<ISharedPlayerManager>();

        server.Post(() =>
        {
            confMan.SetCVar(CVars.NetPVS, true);
            confMan.SetCVar(CVars.NetPvsSessionMetrics, true);
        });

        await RunTicksSync(server, client, 5);

        EntityUid other = default;
        EntityCoordinates coords = default;
        await server.WaitPost(() =>
        {
            var map = server.System<SharedMapSystem>().CreateMap();
            coords = new EntityCoordinates(map, default);
            var player = sEntMan.SpawnEntity(null, coords);
            other = sEntMan.SpawnEntity(null, coords);

            var session = sPlayerMan.Sessions.First();
            server.PlayerMan.SetAttachedEntity(session, player);
            sPlayerMan.JoinGame(session);
        });

        await RunTicksSync(server, client, 5);

        var seconds = Phases.Select(PvsSystem.SessionSecondsRecorded).ToArray();
        var counts = Kinds.Select(PvsSystem.SessionEntitiesCounted).ToArray();
        var lagSamples = PvsSystem.AckLagSamples;

        // Something in view changes, so a state carries an entity.
        await server.WaitPost(() =>
            sEntMan.System<SharedTransformSystem>().SetCoordinates(other, coords.Offset(new System.Numerics.Vector2(1, 0))));
        await RunTicksSync(server, client, 20);

        Assert.Multiple(() =>
        {
            for (var i = 0; i < Phases.Length; i++)
            {
                Assert.That(PvsSystem.SessionSecondsRecorded(Phases[i]), Is.GreaterThan(seconds[i]),
                    $"no time recorded for phase {Phases[i]}");
            }

            for (var i = 0; i < Kinds.Length; i++)
            {
                Assert.That(PvsSystem.SessionEntitiesCounted(Kinds[i]), Is.GreaterThan(counts[i]),
                    $"no entities counted for {Kinds[i]}");
            }

            Assert.That(PvsSystem.AckLagSamples, Is.GreaterThan(lagSamples), "no ack lag recorded");
        });
    }

    /// <summary>
    /// With metrics on, sampled ticks count what each system, each part of the tick and the PVS work allocate.
    /// </summary>
    [Test]
    public async Task SampledTicksCountAllocations()
    {
        var options = new ServerIntegrationOptions();
        options.BeforeStart += () =>
            IoCManager.Resolve<IEntitySystemManager>().LoadExtraSystemType<AllocatingTestSystem>();
        await using var pair = await StartConnectedPair(options);
        var (client, server) = pair;

        // Set directly: the cvar would also open the metrics endpoint.
        var systems = (EntitySystemManager) server.ResolveDependency<IEntitySystemManager>();
        var confMan = server.ResolveDependency<IConfigurationManager>();
        await RunTicksSync(server, client, 5);
        await server.WaitPost(() =>
        {
            systems.MetricsEnabled = true;
            confMan.SetCVar(CVars.MetricsAllocationSampleInterval, 0);

            // Only players in the game are sent states.
            var map = server.System<SharedMapSystem>().CreateMap();
            var player = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, default));
            var session = server.PlayerMan.Sessions.First();
            server.PlayerMan.SetAttachedEntity(session, player);
            server.PlayerMan.JoinGame(session);
        });

        await RunTicksSync(server, client, 5);
        Assert.That(EntitySystemManager.SystemBytesAllocated(nameof(AllocatingTestSystem)), Is.Zero,
            "counted while sampling is off");

        await server.WaitPost(() => confMan.SetCVar(CVars.MetricsAllocationSampleInterval, 4));
        await RunTicksSync(server, client, 20);

        // Five ticks in twenty, each with one array and its header.
        const int size = AllocatingTestSystem.Size;
        Assert.That(EntitySystemManager.SystemBytesAllocated(nameof(AllocatingTestSystem)),
            Is.InRange(size * 4, size * 5 + 5 * 1024));
        Assert.That(BaseServer.AreaBytesAllocated("Entities"), Is.GreaterThanOrEqualTo(size * 4));
        Assert.That(BaseServer.AreaBytesAllocated("Process"), Is.GreaterThanOrEqualTo(size * 4));
        Assert.That(PvsSystem.SessionBytesAllocated("build"), Is.GreaterThan(0));
    }

    [Reflect(false)]
    public sealed class AllocatingTestSystem : EntitySystem
    {
        public const int Size = 50_000;
        public byte[]? Last;

        public override void Update(float frameTime)
        {
            Last = new byte[Size];
        }
    }
}
