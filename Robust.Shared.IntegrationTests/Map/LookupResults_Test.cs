using System;
using System.Collections.Generic;
using System.Numerics;
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.BroadPhase;
using Robust.Shared.Physics.Collision;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Shapes;
using Robust.Shared.Physics.Systems;
using Robust.UnitTesting.Server;

namespace Robust.UnitTesting.Shared.Map;

/// <summary>
/// Lupine: grid and entity lookups pass their state by reference and skip GJK where it isn't needed. On random grids,
/// entities and queries they find what the code before that found, in the same order.
/// </summary>
[TestFixture]
public sealed class LookupResults_Test
{
    [Test]
    public void SameAsBefore([Values(0f, 30_000f)] float origin)
    {
        var random = new Random(1226);
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var entMan = sim.Resolve<IEntityManager>();
        var maps = entMan.System<SharedMapSystem>();
        var lookup = entMan.System<EntityLookupSystem>();
        var physics = entMan.System<SharedPhysicsSystem>();
        var fixtures = entMan.System<FixtureSystem>();
        var xforms = entMan.System<SharedTransformSystem>();
        var (map, mapId) = sim.CreateMap();
        var centre = new Vector2(origin, -origin);

        Vector2 Near(float size) => new Vector2(random.NextSingle() - 0.5f, random.NextSingle() - 0.5f) * size;

        var parents = new List<EntityUid> { map };
        for (var i = 0; i < 40; i++)
        {
            var grid = maps.CreateGridEntity(mapId);
            var width = random.Next(1, 40);
            var height = random.Next(1, 40);
            for (var x = 0; x < width; x++)
            {
                maps.SetTile(grid, new Vector2i(x, 0), new Tile(1));
            }

            for (var y = 0; y < height; y++)
            {
                maps.SetTile(grid, new Vector2i(0, y), new Tile(1));
            }

            xforms.SetWorldPosition(grid.Owner, centre + Near(150));
            xforms.SetLocalRotation(grid.Owner, random.NextSingle() * MathF.Tau);
            parents.Add(grid.Owner);
        }

        for (var i = 0; i < 1500; i++)
        {
            var parent = parents[random.Next(parents.Count)];
            var at = parent == map ? centre + Near(150) : new Vector2(random.NextSingle(), random.NextSingle()) * 20;
            var uid = entMan.SpawnAttachedTo(null, new EntityCoordinates(parent, at));
            xforms.SetLocalRotation(uid, random.Next(2) == 0 ? 0 : random.NextSingle() * MathF.Tau);
            if (random.Next(3) == 0)
                continue;

            var body = entMan.AddComponent<PhysicsComponent>(uid);
            physics.SetBodyType(uid, random.Next(2) == 0 ? BodyType.Dynamic : BodyType.Static, body: body);
            IPhysShape shape;
            if (random.Next(2) == 0)
            {
                shape = new PhysShapeCircle(0.1f + random.NextSingle());
            }
            else
            {
                var box = new PolygonShape();
                box.SetAsBox(0.1f + random.NextSingle(), 0.1f + random.NextSingle());
                shape = box;
            }

            fixtures.CreateFixture(uid, "fix1", new Fixture(shape, 1, 1, random.Next(4) != 0), body: body);
            physics.SetCanCollide(uid, true, body: body);
        }

        var foundGrids = 0;
        var foundEntities = 0;
        for (var i = 0; i < 1500; i++)
        {
            var at = centre + Near(170);
            var size = random.Next(3) == 0 ? 0.1f : random.NextSingle() * 30f;
            var box = Box2.CenteredAround(at, new Vector2(0.01f + size * random.NextSingle(), 0.01f + size * random.NextSingle()));
            var rotated = new Box2Rotated(box, random.NextSingle() * MathF.Tau, at);
            var circle = new PhysShapeCircle(0.01f + size / 2f, at);
            var approx = random.Next(2) == 0;

            foundGrids += CompareGrids(new SlimPolygon(box), approx,
                (ref List<EntityUid> state, GridCallback<List<EntityUid>> callback) =>
                    maps.FindGridsIntersecting(mapId, box, ref state, callback, approx, includeMap: false));
            foundGrids += CompareGrids(new SlimPolygon(rotated), approx,
                (ref List<EntityUid> state, GridCallback<List<EntityUid>> callback) =>
                    maps.FindGridsIntersecting(mapId, rotated, ref state, callback, approx, includeMap: false));
            foundGrids += CompareGrids(circle, approx,
                (ref List<EntityUid> state, GridCallback<List<EntityUid>> callback) =>
                    maps.FindGridsIntersecting(mapId, circle, Transform.Empty, ref state, callback, approx, includeMap: false));

            var flags = LookupFlags.Uncontained;
            if (random.Next(2) == 0)
                flags &= ~LookupFlags.Sensors;
            if (random.Next(4) == 0)
                flags |= LookupFlags.Approximate;

            foundEntities += CompareEntities(new SlimPolygon(box), flags, set => lookup.GetEntitiesIntersecting(mapId, box, set, flags));
            foundEntities += CompareEntities(circle, flags,
                set => lookup.GetEntitiesInRange(mapId, at, circle.Radius, set, flags));

            var any = new HashSet<EntityUid>();
            GetEntities(circle, flags, any);
            Assert.That(lookup.AnyEntitiesInRange(new MapCoordinates(at, mapId), circle.Radius, flags), Is.EqualTo(any.Count > 0));
        }

        Assert.That(foundGrids, Is.GreaterThan(1000));
        Assert.That(foundEntities, Is.GreaterThan(1000));
        return;

        int CompareGrids<T>(T shape, bool approx, FindGrids find) where T : IPhysShape
        {
            var expected = GetGrids(shape, approx);

            var found = new List<EntityUid>();
            find(ref found, static (EntityUid uid, MapGridComponent _, ref List<EntityUid> state) =>
            {
                state.Add(uid);
                return true;
            });
            Assert.That(found, Is.EqualTo(expected));

            // The callback can put another state in its place, and stop.
            var first = new List<EntityUid>();
            find(ref first, static (EntityUid uid, MapGridComponent _, ref List<EntityUid> state) =>
            {
                state = new List<EntityUid> { uid };
                return false;
            });
            Assert.That(first, Is.EqualTo(expected.GetRange(0, Math.Min(1, expected.Count))));
            return expected.Count;
        }

        int CompareEntities<T>(T shape, LookupFlags flags, Action<HashSet<EntityUid>> find) where T : IPhysShape
        {
            var expected = new HashSet<EntityUid>();
            GetEntities(shape, flags, expected);
            var found = new HashSet<EntityUid>();
            find(found);
            Assert.That(found, Is.EqualTo(expected), "different entities, or in another order");
            return expected.Count;
        }

        // What follows is the code as it was, without the generic states.
        List<EntityUid> GetGrids<T>(T shape, bool approx) where T : IPhysShape
        {
            var result = new List<EntityUid>();
            var bounds = shape.ComputeAABB(Transform.Empty, 0);
            var tree = entMan.GetComponent<GridTreeComponent>(map).Tree;
            tree.Query(proxy =>
            {
                var (uid, fixturesComp, grid) = tree.GetUserData(proxy);
                var chunks = maps.GetLocalMapChunks(uid, grid, xforms.GetInvWorldMatrix(uid).TransformBox(bounds));
                if (approx)
                {
                    if (chunks.MoveNext(out _))
                        result.Add(uid);
                    return true;
                }

                var transform = physics.GetPhysicsTransform(uid);
                while (chunks.MoveNext(out var chunk))
                {
                    foreach (var id in chunk.Fixtures)
                    {
                        var fixture = fixturesComp.Fixtures[id];
                        for (var j = 0; j < fixture.Shape.ChildCount; j++)
                        {
                            if (!CollisionManager.TestOverlapGjk(shape, 0, fixture.Shape, j, Transform.Empty, transform))
                                continue;

                            result.Add(uid);
                            return true;
                        }
                    }
                }

                return true;
            }, bounds);
            return result;
        }

        void GetEntities<T>(T shape, LookupFlags flags, HashSet<EntityUid> result) where T : IPhysShape
        {
            foreach (var grid in GetGrids(shape, true))
            {
                GetLocalEntities(grid, shape, flags, result);
            }

            GetLocalEntities(map, shape, flags, result);
        }

        void GetLocalEntities<T>(EntityUid uid, T shape, LookupFlags flags, HashSet<EntityUid> result) where T : IPhysShape
        {
            var broadphase = entMan.GetComponent<BroadphaseComponent>(uid);
            var transform = physics.GetRelativePhysicsTransform(Transform.Empty, uid);
            var bounds = shape.ComputeAABB(transform, 0);
            var approx = (flags & LookupFlags.Approximate) != 0;
            var sensors = (flags & LookupFlags.Sensors) != 0;

            foreach (var tree in new[] { ((DynamicTreeBroadPhase) broadphase.DynamicTree).Tree, ((DynamicTreeBroadPhase) broadphase.StaticTree).Tree })
            {
                tree.Query(id =>
                {
                    var proxy = tree.GetUserData(id)!;
                    if (!proxy.AABB.Intersects(bounds) || !sensors && !proxy.Fixture.Hard)
                        return true;

                    if (approx || CollisionManager.TestOverlapGjk(shape, 0, proxy.Fixture.Shape, proxy.ChildIndex, transform, physics.GetLocalPhysicsTransform(proxy.Entity)))
                        result.Add(proxy.Entity);
                    return true;
                }, bounds);
            }

            var sundries = new List<EntityUid>();
            foreach (var tree in new[] { broadphase.StaticSundriesTree._b2Tree, broadphase.SundriesTree._b2Tree })
            {
                tree.Query(id =>
                {
                    sundries.Add(tree.GetUserData(id));
                    return true;
                }, bounds);
            }

            foreach (var ent in sundries)
            {
                // These have no fixtures here, so they count by their position.
                if (approx || fixtures.TestPoint(shape, transform, physics.GetLocalPhysicsTransform(ent).Position))
                    result.Add(ent);
            }
        }
    }

    private delegate void FindGrids(ref List<EntityUid> state, GridCallback<List<EntityUid>> callback);
}