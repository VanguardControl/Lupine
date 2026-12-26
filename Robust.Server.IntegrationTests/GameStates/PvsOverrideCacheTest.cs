using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;

namespace Robust.UnitTesting.Server.GameStates;

/// <summary>
/// Lupine: the lists of global overrides and force-sent entities are kept between ticks. Debug builds put them together
/// again each tick and compare (PvsSystem.VerifyOverrideCache), so this only has to change things.
/// </summary>
public sealed class PvsOverrideCacheTest : RobustIntegrationTest
{
#if DEBUG
    [Test]
    public async Task ListsFollowEveryChange([Values] bool forceDelta)
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;
        var entMan = server.EntMan;
        var maps = server.System<SharedMapSystem>();
        var xforms = server.System<SharedTransformSystem>();
        var overrides = server.System<PvsOverrideSystem>();
        var confMan = server.ResolveDependency<IConfigurationManager>();
        var random = new Random(1226);
        var entities = new List<EntityUid>();
        var roots = new List<EntityUid>();

        await RunTicksSync(server, client, 5);
        await server.WaitPost(() =>
        {
            confMan.SetCVar(CVars.NetPVS, true);
            confMan.SetCVar(CVars.NetPvsForceDelta, forceDelta);
            roots.Add(maps.CreateMap());
            roots.Add(maps.CreateMap());

            var player = entMan.SpawnAttachedTo(null, new EntityCoordinates(roots[0], default));
            var session = server.PlayerMan.Sessions.First();
            server.PlayerMan.SetAttachedEntity(session, player);
            server.PlayerMan.JoinGame(session);
        });

        for (var i = 0; i < 300; i++)
        {
            await server.WaitPost(() =>
            {
                for (var n = random.Next(3); n >= 0; n--)
                {
                    Change();
                }
            });
            await RunTicksSync(server, client, 1);
        }

        return;

        void Change()
        {
            entities.RemoveAll(x => !entMan.EntityExists(x));
            roots.RemoveAll(x => !entMan.EntityExists(x));
            var parents = roots.Concat(entities).ToList();
            var any = entities.Count == 0 ? roots[0] : entities[random.Next(entities.Count)];

            switch (random.Next(9))
            {
                case 0:
                    var map = entMan.GetComponent<MapComponent>(roots[random.Next(2)]).MapId;
                    var grid = maps.CreateGridEntity(map);
                    maps.SetTile(grid, Vector2i.Zero, new Tile(1));
                    xforms.SetWorldPosition(grid.Owner, new Vector2(roots.Count * 5, 0));
                    roots.Add(grid.Owner);
                    break;
                case 1 or 2:
                    entities.Add(entMan.SpawnAttachedTo(null, new EntityCoordinates(parents[random.Next(parents.Count)], default)));
                    break;
                case 3 when entities.Count > 0:
                    var parent = parents[random.Next(parents.Count)];
                    if (parent != any && !xforms.ContainsEntity(any, parent))
                        xforms.SetCoordinates(any, new EntityCoordinates(parent, default));
                    break;
                case 4:
                    overrides.AddGlobalOverride(any);
                    break;
                case 5:
                    overrides.RemoveGlobalOverride(any);
                    break;
                case 6:
                    overrides.AddForceSend(any);
                    break;
                case 7 when entities.Count > 0:
                    overrides.RemoveForceSend(any);
                    break;
                case 8 when entities.Count > 10:
                    entMan.DeleteEntity(random.Next(4) == 0 && roots.Count > 3 ? roots[^1] : any);
                    break;
            }
        }
    }
#endif
}