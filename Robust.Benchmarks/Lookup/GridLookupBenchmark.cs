using System.Collections.Generic;
using System.Numerics;
using BenchmarkDotNet.Attributes;
using Robust.Shared.Analyzers;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Systems;
using Robust.UnitTesting.Server;

namespace Robust.Benchmarks.Lookup;

/// <summary>
/// Entity and grid lookups on a map with many grids, around points on one large, crowded grid.
/// </summary>
[Virtual, MemoryDiagnoser]
public class GridLookupBenchmark
{
    private const int Queries = 256;
    private const int StationSize = 80;

    private IEntityManager _entMan = default!;
    private EntityLookupSystem _lookup = default!;
    private SharedMapSystem _maps = default!;
    private MapId _mapId;
    private readonly Vector2[] _points = new Vector2[Queries];
    private readonly HashSet<EntityUid> _results = new();
    private readonly HashSet<Entity<PhysicsComponent>> _bodies = new();
    private List<Entity<MapGridComponent>> _grids = new();

    [Params(1500)]
    public int Grids;

    [GlobalSetup]
    public void GlobalSetup()
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        _entMan = sim.Resolve<IEntityManager>();
        _lookup = _entMan.System<EntityLookupSystem>();
        _maps = _entMan.System<SharedMapSystem>();
        var xforms = _entMan.System<SharedTransformSystem>();
        var physics = _entMan.System<SharedPhysicsSystem>();
        var fixtures = _entMan.System<FixtureSystem>();
        var random = new System.Random(1226);

        (_, _mapId) = sim.CreateMap();

        var station = _maps.CreateGridEntity(_mapId);
        for (var x = 0; x < StationSize; x++)
        {
            for (var y = 0; y < StationSize; y++)
            {
                _maps.SetTile(station, new Vector2i(x, y), new Tile(1));
            }
        }

        xforms.SetLocalRotation(station.Owner, Angle.FromDegrees(20));

        for (var i = 0; i < Grids; i++)
        {
            var grid = _maps.CreateGridEntity(_mapId);
            var size = random.Next(2, 12);
            for (var x = 0; x < size; x++)
            {
                _maps.SetTile(grid, new Vector2i(0, x), new Tile(1));
                _maps.SetTile(grid, new Vector2i(x, 0), new Tile(1));
            }

            xforms.SetWorldPosition(grid.Owner, new Vector2(NextFloat(random, -4000, 4000), NextFloat(random, -4000, 4000)));
        }

        for (var i = 0; i < 8000; i++)
        {
            var pos = new Vector2(NextFloat(random, 0.5f, StationSize - 0.5f), NextFloat(random, 0.5f, StationSize - 0.5f));
            var uid = _entMan.SpawnAttachedTo(null, new EntityCoordinates(station.Owner, pos));

            // Two in three have a body, and a fifth of those can move.
            if (i % 3 == 0)
                continue;

            var xform = _entMan.GetComponent<TransformComponent>(uid);
            var body = _entMan.AddComponent<PhysicsComponent>(uid);
            physics.SetBodyType(uid, i % 5 == 0 ? BodyType.Dynamic : BodyType.Static, body: body);
            var shape = new PolygonShape();
            shape.SetAsBox(0.4f, 0.4f);
            fixtures.CreateFixture(uid, "fix1", new Fixture(shape, 1, 1, true), body: body, xform: xform);
            physics.SetCanCollide(uid, true, body: body);
        }

        var matrix = xforms.GetWorldMatrix(station.Owner);
        for (var i = 0; i < Queries; i++)
        {
            _points[i] = Vector2.Transform(
                new Vector2(NextFloat(random, 5, StationSize - 5), NextFloat(random, 5, StationSize - 5)),
                matrix);
        }
    }

    private static float NextFloat(System.Random random, float min, float max)
    {
        return min + random.NextSingle() * (max - min);
    }

    [Benchmark(OperationsPerInvoke = Queries)]
    public int FindGrids()
    {
        var count = 0;
        foreach (var point in _points)
        {
            _grids.Clear();
            _maps.FindGridsIntersecting(_mapId, Box2.CenteredAround(point, new Vector2(4, 4)), ref _grids, approx: true, includeMap: false);
            count += _grids.Count;
        }

        return count;
    }

    /// <summary>With a state the size of the one the physics grid collisions use.</summary>
    [Benchmark(OperationsPerInvoke = Queries)]
    public int FindGridsLargeState()
    {
        var count = 0;
        var xforms = _entMan.GetEntityQuery<TransformComponent>();
        var physics = _entMan.GetEntityQuery<PhysicsComponent>();
        var fixtures = _entMan.GetEntityQuery<FixturesComponent>();
        foreach (var point in _points)
        {
            var state = (_maps, _lookup, _entMan, _results, Matrix3x2.Identity, Matrix3x2.Identity, xforms, physics, fixtures, Count: 0);
            _maps.FindGridsIntersecting(_mapId, Box2.CenteredAround(point, new Vector2(4, 4)), ref state,
                static (EntityUid _, MapGridComponent _, ref (
                    SharedMapSystem, EntityLookupSystem, IEntityManager, HashSet<EntityUid>, Matrix3x2, Matrix3x2,
                    EntityQuery<TransformComponent>, EntityQuery<PhysicsComponent>, EntityQuery<FixturesComponent>,
                    int Count) state) =>
                {
                    state.Count++;
                    return true;
                }, approx: true, includeMap: false);
            count += state.Count;
        }

        return count;
    }

    [Benchmark(OperationsPerInvoke = Queries)]
    public int TryFindGridAt()
    {
        var count = 0;
        foreach (var point in _points)
        {
            if (_maps.TryFindGridAt(_mapId, point, out _, out _))
                count++;
        }

        return count;
    }

    [Benchmark(OperationsPerInvoke = Queries)]
    [Arguments(0.5f)]
    [Arguments(5f)]
    public int EntitiesInRange(float range)
    {
        var count = 0;
        foreach (var point in _points)
        {
            _results.Clear();
            _lookup.GetEntitiesInRange(_mapId, point, range, _results);
            count += _results.Count;
        }

        return count;
    }

    [Benchmark(OperationsPerInvoke = Queries)]
    public int EntitiesInBox()
    {
        var count = 0;
        foreach (var point in _points)
        {
            _results.Clear();
            _lookup.GetEntitiesIntersecting(_mapId, Box2.CenteredAround(point, new Vector2(3, 3)), _results);
            count += _results.Count;
        }

        return count;
    }

    [Benchmark(OperationsPerInvoke = Queries)]
    public int ComponentsInRange()
    {
        var count = 0;
        foreach (var point in _points)
        {
            _bodies.Clear();
            _lookup.GetEntitiesInRange(_mapId, point, 3f, _bodies);
            count += _bodies.Count;
        }

        return count;
    }
}
