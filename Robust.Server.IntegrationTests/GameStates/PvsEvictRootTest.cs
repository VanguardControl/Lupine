using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Server.GameStates;

/// <summary>
/// Lupine: evicting what a client holds under a range-limited root gives the same result whether it goes down from the
/// root or up from what the client holds, and the same as walking the whole subtree.
/// </summary>
public sealed class PvsEvictRootTest : RobustIntegrationTest
{
    [Test]
    public async Task EvictsTheSameAsWalkingTheSubtree()
    {
        var options = new ServerIntegrationOptions { Pool = false };
        options.CVarOverrides[CVars.NetPVS.Name] = "true";
        var server = StartServer(options);
        await server.WaitIdleAsync();
        var session = await server.AddDummySession();
        await server.WaitRunTicks(5);

        await server.WaitAssertion(() =>
        {
            var pvs = server.System<PvsSystem>();
            var maps = server.System<SharedMapSystem>();
            var entMan = server.EntMan;
            var random = new Random(1226);
            pvs.CacheSessionData([session]);
            var data = pvs.PlayerData[session];
            var tick = server.Timing.CurTick;

            for (var round = 0; round < 40; round++)
            {
                // Two roots, one of them under the other in some rounds, and a map that isn't evicted.
                var map = maps.CreateMap();
                var otherMap = maps.CreateMap();
                var grid = maps.CreateGridEntity(map).Owner;
                var nested = maps.CreateGridEntity(map).Owner;
                EntityUid[] roots = (round % 3) switch
                {
                    0 => [grid],
                    1 => [grid, nested],
                    _ => [map, nested],
                };

                var count = random.Next(1, round % 2 == 0 ? 400 : PvsSystem.EvictWalkLimit * 5);
                var all = new List<EntityUid> { map, otherMap, grid, nested };
                for (var i = 0; i < count; i++)
                {
                    // Mostly directly on a root, as most entities are.
                    var parent = random.Next(4) == 0 ? all[random.Next(all.Count)] : all[random.Next(4)];
                    all.Add(entMan.SpawnAttachedTo(null, new EntityCoordinates(parent, default)));
                }

                var held = new Dictionary<EntityUid, PvsData>();
                foreach (var uid in all)
                {
                    var meta = entMan.GetComponent<MetaDataComponent>(uid);
                    if (random.Next(200) == 0)
                        entMan.SetLifeStage(meta, EntityLifeStage.Terminating);

                    // Never sent, sent before, already evicted, or in this tick's state.
                    var entry = random.Next(8) switch
                    {
                        < 3 => default,
                        3 => new PvsData { Evicted = new GameTick(1) },
                        4 => new PvsData { LastSeen = tick },
                        _ => new PvsData { LastSeen = new GameTick(1), EntityLastAcked = new GameTick(1) },
                    };

                    data.DataMemory.GetRef(meta.PvsData.Index) = entry;
                    held[uid] = entry;
                }

                var expected = new HashSet<NetEntity>();
                foreach (var root in roots)
                {
                    Walk(entMan, root, tick, held, expected);
                }

                data.Evicted.Clear();
                data.EvictedRoots.Clear();
                data.EvictedRoots.AddRange(roots.Select(x => entMan.GetNetEntity(x)));
                pvs.EvictRootDescendants(data);

                Assert.That(data.EvictedRoots, Is.Empty);
                Assert.That(data.Evicted.All(x => x.Tick == tick));

                var order = new Dictionary<NetEntity, int>();
                foreach (var (entity, _) in data.Evicted)
                {
                    Assert.That(order.TryAdd(entity, order.Count), "evicted twice");
                }

                Assert.That(expected.SetEquals(order.Keys), $"round {round}: {expected.Count} expected, got {order.Count}");

                foreach (var uid in all)
                {
                    var net = entMan.GetNetEntity(uid);
                    var entry = data.DataMemory.GetRef(entMan.GetComponent<MetaDataComponent>(uid).PvsData.Index);
                    var want = expected.Contains(net) ? new PvsData { Evicted = tick } : held[uid];
                    Assert.That(entry, Is.EqualTo(want));

                    // The client deletes from the end of the list, so children have to come after their parents.
                    var parent = entMan.GetComponent<TransformComponent>(uid).ParentUid;
                    if (order.TryGetValue(net, out var at)
                        && parent.IsValid()
                        && order.TryGetValue(entMan.GetNetEntity(parent), out var parentAt))
                    {
                        Assert.That(at, Is.GreaterThan(parentAt), "a child is listed before its parent");
                    }
                }

                foreach (var uid in all)
                {
                    var meta = entMan.GetComponent<MetaDataComponent>(uid);
                    if (meta.EntityLifeStage == EntityLifeStage.Terminating)
                        entMan.SetLifeStage(meta, EntityLifeStage.MapInitialized);
                }

                data.Evicted.Clear();
                entMan.DeleteEntity(map);
                entMan.DeleteEntity(otherMap);
            }
        });
    }

    /// <summary>The eviction as it was: down through everything there is under the root.</summary>
    private static void Walk(
        IEntityManager entMan,
        EntityUid root,
        GameTick tick,
        Dictionary<EntityUid, PvsData> held,
        HashSet<NetEntity> evicted)
    {
        var children = entMan.GetComponent<TransformComponent>(root).ChildEnumerator;
        while (children.MoveNext(out var child))
        {
            var meta = entMan.GetComponent<MetaDataComponent>(child);
            if (meta.EntityLifeStage >= EntityLifeStage.Terminating)
                continue;

            var seen = held[child].LastSeen;
            if (seen != GameTick.Zero && seen != tick)
                evicted.Add(meta.NetEntity);

            Walk(entMan, child, tick, held, evicted);
        }
    }
}