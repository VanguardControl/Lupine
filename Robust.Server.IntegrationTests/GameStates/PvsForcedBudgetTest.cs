using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Server.GameObjects;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Server.GameStates;

/// <summary>
/// Lupine: the force-sent grids a client doesn't have yet are spread over several states (net.pvs_forced_budget), and it
/// has all of them in the end. See PvsSystem.ForcedBudget.cs.
/// </summary>
public sealed class PvsForcedBudgetTest : RobustIntegrationTest
{
#if DEBUG
    private const int Grids = 60;
    private const int Budget = 20;

    /// <param name="sessionList">Whether the grids are force-sent to this player only, as map-scoped PVS does.</param>
    [Test]
    public async Task GridsAreSpreadOverStates([Values] bool sessionList, [Values] bool delta)
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;

        var entMan = server.EntMan;
        var cEntMan = client.EntMan;
        var maps = server.System<SharedMapSystem>();
        var xforms = server.System<SharedTransformSystem>();
        var overrides = server.System<PvsOverrideSystem>();
        var confMan = server.ResolveDependency<IConfigurationManager>();
        var stateMan = client.ResolveDependency<Robust.Client.GameStates.IClientGameStateManager>();

        server.Post(() =>
        {
            confMan.SetCVar(CVars.NetPVS, true);
            confMan.SetCVar(CVars.NetPvsForceDelta, delta);
            confMan.SetCVar(CVars.NetPvsSessionForceDelta, delta);
            confMan.SetCVar(CVars.NetPvsForcedBudget, Budget);
        });
        await RunTicksSync(server, client, 10);

        var fullStates = 0;
        var joined = GameTick.MaxValue - 10;
        var grids = new HashSet<NetEntity>();
        stateMan.GameStateApplied += args =>
        {
            // Someone who joins gets one on each tick until the first is acked.
            if (args.AppliedState.FromSequence == GameTick.Zero && args.AppliedState.ToSequence > joined + 5)
                fullStates++;
        };

        EntityUid map = default, home = default, passenger = default, carrier = default;
        ICommonSession session = default!;
        await server.WaitPost(() =>
        {
            joined = server.Timing.CurTick;
            map = maps.CreateMap();
            session = server.PlayerMan.Sessions.First();
            for (var i = 0; i < Grids; i++)
            {
                var gridEnt = maps.CreateGridEntity(map);
                maps.SetTile(gridEnt, Vector2i.Zero, new Tile(1));
                var grid = gridEnt.Owner;
                xforms.SetWorldPosition(grid, new Vector2(1000 + i * 10, 0));
                grids.Add(entMan.GetNetEntity(grid));
                carrier = grid;

                if (!sessionList)
                    continue;

                overrides.SetRangeLimited(grid, true);
                overrides.AddForceSend(grid, session);
            }

            // Force-sent, on the last of the grids, which therefore can't wait.
            passenger = entMan.SpawnAttachedTo(null, new EntityCoordinates(carrier, default));
            overrides.AddForceSend(passenger);

            var homeEnt = maps.CreateGridEntity(map);
            maps.SetTile(homeEnt, Vector2i.Zero, new Tile(1));
            home = homeEnt.Owner;
            var player = entMan.SpawnAttachedTo(null, new EntityCoordinates(home, new Vector2(0.5f, 0.5f)));
            server.PlayerMan.SetAttachedEntity(session, player);
            server.PlayerMan.JoinGame(session);
        });

        var most = await Run(6);
        Assert.That(cEntMan.TryGetEntity(entMan.GetNetEntity(home), out _), "the player's own grid had to wait");
        Assert.That(cEntMan.TryGetEntity(entMan.GetNetEntity(passenger), out var cPassenger), "a force-sent entity had to wait");
        Assert.That(cEntMan.GetNetEntity(cEntMan.GetComponent<TransformComponent>(cPassenger!.Value).ParentUid),
            Is.EqualTo(entMan.GetNetEntity(carrier)));

        most = System.Math.Max(most, await Run(40));
        await AssertAll();
        Assert.That(most, Is.InRange(1, Budget / 2 + 1), "too many new grids in one state");
        Assert.That(fullStates, Is.Zero, "client asked for a full state");

        // A change on a grid that came late still arrives.
        await server.WaitPost(() => server.System<MetaDataSystem>().SetEntityName(entMan.GetEntity(grids.First()), "renamed"));
        await RunTicksSync(server, client, 10);
        await client.WaitPost(() => Assert.That(
            cEntMan.GetComponent<MetaDataComponent>(cEntMan.GetEntity(grids.First())).EntityName,
            Is.EqualTo("renamed")));

        // The same after a full state.
        await client.WaitPost(() => stateMan.RequestFullState());
        most = await Run(60);
        await AssertAll();
        Assert.That(most, Is.InRange(1, Budget / 2 + 1), "too many new grids in the full state");
        Assert.That(fullStates, Is.Positive);
        return;

        // The most grids that one state brought.
        async Task<int> Run(int ticks)
        {
            var highest = 0;
            for (var i = 0; i < ticks; i++)
            {
                var before = Sent();
                await RunTicksSync(server, client, 1);
                var after = Sent();
                highest = System.Math.Max(highest, after < before ? after : after - before);
            }

            return highest;
        }

        int Sent()
        {
            return server.System<PvsSystem>().PlayerData.TryGetValue(session, out var data)
                ? grids.Count(x => data.DataMemory
                    .GetRef(entMan.GetComponent<MetaDataComponent>(entMan.GetEntity(x)).PvsData.Index)
                    .LastSeen != GameTick.Zero)
                : 0;
        }

        async Task AssertAll()
        {
            await client.WaitPost(() =>
            {
                foreach (var net in grids)
                {
                    Assert.That(cEntMan.TryGetEntityData(net, out var uid, out var meta), "a grid never arrived");
                    Assert.That(meta!.Flags & MetaDataFlags.Detached, Is.EqualTo(MetaDataFlags.None));
                    Assert.That(cEntMan.GetComponent<TransformComponent>(uid!.Value).ParentUid.IsValid());
                }
            });
        }
    }

    /// <summary>
    /// A burst of new grids doesn't make the server go through the grids a client already has.
    /// </summary>
    [Test]
    public async Task BurstLeavesHeldGridsAlone([Values] bool sessionList)
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;
        var world = await Setup(server, client, sessionList, delta: true, Budget);

        var held = new List<EntityUid>();
        await server.WaitPost(() =>
        {
            for (var i = 0; i < 30; i++)
            {
                held.Add(world.AddGrid(new Vector2(1000 + i * 10, 0)));
            }
        });
        await RunTicksSync(server, client, 40);

        var burst = new List<EntityUid>();
        var incomplete = world.Data.ForceIncomplete;
        var seen = held.ToDictionary(x => x, world.LastSeen);
        await server.WaitPost(() =>
        {
            for (var i = 0; i < 60; i++)
            {
                burst.Add(world.AddGrid(new Vector2(1000 + i * 10, 500)));
            }
        });

        var most = 0;
        for (var i = 0; i < 30; i++)
        {
            var before = burst.Count(x => world.LastSeen(x) != GameTick.Zero);
            await RunTicksSync(server, client, 1);
            most = System.Math.Max(most, burst.Count(x => world.LastSeen(x) != GameTick.Zero) - before);
        }

        Assert.That(most, Is.InRange(1, Budget / 2));
        Assert.That(world.Data.ForceIncomplete, Is.EqualTo(incomplete), "the session has to take the full walk");
        foreach (var uid in held)
        {
            Assert.That(world.LastSeen(uid), Is.EqualTo(seen[uid]), "a held grid was gone through again");
        }

        Assert.That(world.Data.ForceWaiting, Is.Empty);
        await world.AssertOnClient(burst.Concat(held));

        // Changes on both kinds still arrive.
        await server.WaitPost(() =>
        {
            server.System<MetaDataSystem>().SetEntityName(held[0], "old");
            server.System<MetaDataSystem>().SetEntityName(burst[^1], "new");
        });
        await RunTicksSync(server, client, 10);
        await client.WaitPost(() =>
        {
            Assert.That(world.ClientName(held[0]), Is.EqualTo("old"));
            Assert.That(world.ClientName(burst[^1]), Is.EqualTo("new"));
        });
    }

    /// <summary>
    /// Bare grids near any of the player's eyes don't wait, though they have no PVS chunk. Of the rest, the nearest come first.
    /// </summary>
    [Test]
    public async Task GridsInViewComeFirst([Values] bool sessionList, [Values] bool delta)
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;
        var world = await Setup(server, client, sessionList, delta, budget: 1);

        var far = new List<EntityUid>();
        EntityUid near = default, atCamera = default;
        await server.WaitPost(() =>
        {
            var camera = server.EntMan.SpawnAttachedTo(null, new EntityCoordinates(world.Map, new Vector2(-3000, 0)));
            server.System<ViewSubscriberSystem>().AddViewSubscriber(camera, world.Session);
            var other = server.EntMan.SpawnAttachedTo(null, new EntityCoordinates(world.Map, new Vector2(-6000, 0)));
            server.System<ViewSubscriberSystem>().AddViewSubscriber(other, world.Session);

            // From far to near.
            for (var i = 20; i > 0; i--)
            {
                far.Add(world.AddGrid(new Vector2(0, 100 + i * 20)));
            }

            near = world.AddGrid(new Vector2(4, 4));
            atCamera = world.AddGrid(new Vector2(-3004, 4));
        });

        await RunTicksSync(server, client, 1);
        Assert.That(world.LastSeen(near), Is.Not.EqualTo(GameTick.Zero), "a grid in view had to wait");
        Assert.That(world.LastSeen(atCamera), Is.Not.EqualTo(GameTick.Zero), "a grid at another eye had to wait");
        Assert.That(far.Count(x => world.LastSeen(x) != GameTick.Zero), Is.LessThanOrEqualTo(1));

        await RunTicksSync(server, client, 6);
        var sent = far.Select(x => world.LastSeen(x) != GameTick.Zero).ToList();
        var first = sent.IndexOf(true);
        Assert.That(first, Is.InRange(1, 19), "none or all of them were sent");
        Assert.That(sent.Skip(first), Is.All.True, "a farther grid came before a nearer one");

        await RunTicksSync(server, client, 40);
        await world.AssertOnClient(far.Append(near).Append(atCamera));
    }

    /// <summary>
    /// Grids that can't be sent yet, as the client is still deleting its copy, take nothing from the budget.
    /// </summary>
    [Test]
    public async Task HeldBackGridsAreFree([Values] bool sessionList, [Values] bool delta)
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;
        var world = await Setup(server, client, sessionList, delta, Budget);

        var evicted = new List<EntityUid>();
        var others = new List<EntityUid>();
        await server.WaitPost(() =>
        {
            // The nearest, so they are tried first, and half of them in view, so they are tried whatever is left.
            for (var i = 0; i < 20; i++)
            {
                var uid = world.AddGrid(i % 2 == 0 ? new Vector2(i / 2 - 5, 3) : new Vector2(100 + i * 10, 100));
                evicted.Add(uid);
                world.Entry(uid).Evicted = server.Timing.CurTick + 15;
                others.Add(world.AddGrid(new Vector2(1000 + i * 10, 500)));
            }
        });

        await RunTicksSync(server, client, 3);
        Assert.That(evicted.All(x => world.LastSeen(x) == GameTick.Zero), "an evicted grid was sent too soon");
        Assert.That(others.Count(x => world.LastSeen(x) != GameTick.Zero), Is.GreaterThanOrEqualTo(Budget / 2),
            "the evicted grids used the budget");

        await RunTicksSync(server, client, 40);
        await world.AssertOnClient(evicted.Concat(others));
    }

    /// <summary>Grids that are joined go together, and right away if the client has one of them.</summary>
    [Test]
    public async Task JoinedGridsGoTogether([Values] bool sessionList, [Values] bool delta)
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;
        var world = await Setup(server, client, sessionList, delta, budget: 1);
        var joints = server.System<SharedJointSystem>();

        EntityUid held = default;
        await server.WaitPost(() => held = world.AddGrid(new Vector2(1000, 0)));
        await RunTicksSync(server, client, 10);

        EntityUid docked = default;
        var chain = new List<EntityUid>();
        var all = new List<EntityUid>();
        await server.WaitPost(() =>
        {
            for (var i = 0; i < 10; i++)
            {
                all.Add(world.AddGrid(new Vector2(300 + i * 20, 0)));
            }

            docked = world.AddGrid(new Vector2(1001, 0));
            joints.CreateWeldJoint(held, docked, "held-docked");

            for (var i = 0; i < 3; i++)
            {
                chain.Add(world.AddGrid(new Vector2(1500 + i, 0)));
            }

            joints.CreateWeldJoint(chain[0], chain[1], "chain-0");
            joints.CreateWeldJoint(chain[1], chain[2], "chain-1");
        });

        await RunTicksSync(server, client, 1);
        Assert.That(world.LastSeen(docked), Is.Not.EqualTo(GameTick.Zero), "a grid docked to one the client has had to wait");

        for (var i = 0; i < 40; i++)
        {
            await RunTicksSync(server, client, 1);
            var sent = chain.Count(x => world.LastSeen(x) != GameTick.Zero);
            Assert.That(sent, Is.EqualTo(0).Or.EqualTo(3), "joined grids came in different states");
        }

        all.AddRange(chain);
        all.Add(docked);
        await world.AssertOnClient(all);
        await client.WaitPost(() =>
        {
            foreach (var (uid, count) in new[] { (held, 1), (docked, 1), (chain[0], 1), (chain[1], 2), (chain[2], 1) })
            {
                var joint = client.EntMan.GetComponent<JointComponent>(client.EntMan.GetEntity(server.EntMan.GetNetEntity(uid)));
                Assert.That(joint.GetJoints, Has.Count.EqualTo(count));
                foreach (var entry in joint.GetJoints.Values)
                {
                    Assert.That(client.EntMan.EntityExists(entry.BodyAUid) && client.EntMan.EntityExists(entry.BodyBUid),
                        "a joint has an invalid body");
                }
            }
        });
    }

    private static async Task<World> Setup(
        ServerIntegrationInstance server,
        ClientIntegrationInstance client,
        bool sessionList,
        bool delta,
        int budget)
    {
        var confMan = server.ResolveDependency<IConfigurationManager>();
        await server.WaitPost(() =>
        {
            confMan.SetCVar(CVars.NetPVS, true);
            confMan.SetCVar(CVars.NetPvsForceDelta, delta);
            confMan.SetCVar(CVars.NetPvsSessionForceDelta, delta);
            confMan.SetCVar(CVars.NetPvsForcedBudget, budget);
        });
        await RunTicksSync(server, client, 10);

        World world = default!;
        await server.WaitPost(() =>
        {
            var map = server.System<SharedMapSystem>().CreateMap();
            var session = server.PlayerMan.Sessions.First();
            var player = server.EntMan.SpawnAttachedTo(null, new EntityCoordinates(map, default));
            server.PlayerMan.SetAttachedEntity(session, player);
            server.PlayerMan.JoinGame(session);
            world = new World(server, client, session, map, sessionList);
        });
        await RunTicksSync(server, client, 10);
        return world;
    }

    private sealed class World(
        ServerIntegrationInstance server,
        ClientIntegrationInstance client,
        ICommonSession session,
        EntityUid map,
        bool sessionList)
    {
        public readonly ICommonSession Session = session;
        public readonly EntityUid Map = map;

        public PvsSession Data => server.System<PvsSystem>().PlayerData[Session];

        public EntityUid AddGrid(Vector2 at)
        {
            var maps = server.System<SharedMapSystem>();
            var grid = maps.CreateGridEntity(Map);
            maps.SetTile(grid, Vector2i.Zero, new Tile(1));
            server.System<SharedTransformSystem>().SetWorldPosition(grid.Owner, at);

            if (sessionList)
            {
                var overrides = server.System<PvsOverrideSystem>();
                overrides.SetRangeLimited(grid.Owner, true);
                overrides.AddForceSend(grid.Owner, Session);
            }

            return grid.Owner;
        }

        public ref PvsData Entry(EntityUid uid)
        {
            return ref Data.DataMemory.GetRef(server.EntMan.GetComponent<MetaDataComponent>(uid).PvsData.Index);
        }

        public GameTick LastSeen(EntityUid uid) => Entry(uid).LastSeen;

        public string ClientName(EntityUid uid)
        {
            return client.EntMan.GetComponent<MetaDataComponent>(client.EntMan.GetEntity(server.EntMan.GetNetEntity(uid))).EntityName;
        }

        public Task AssertOnClient(IEnumerable<EntityUid> grids)
        {
            return client.WaitPost(() =>
            {
                foreach (var uid in grids)
                {
                    Assert.That(client.EntMan.TryGetEntityData(server.EntMan.GetNetEntity(uid), out _, out var meta), "a grid never arrived");
                    Assert.That(meta!.Flags & MetaDataFlags.Detached, Is.EqualTo(MetaDataFlags.None));
                }
            });
        }
    }
#endif
}