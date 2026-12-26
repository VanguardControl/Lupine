using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.Analyzers;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Player;
using Robust.Shared.Timing;
using Robust.UnitTesting;

namespace Robust.Benchmarks.GameStates;

/// <summary>
/// The game state update for many players on one large range-limited grid, with small grids around it. The players have
/// dummy channels, so states are built but not serialised or sent.
/// </summary>
[Virtual, MemoryDiagnoser]
public class PvsBenchmark
{
    private const int GridSize = 200;
    private const int SmallGrids = 2000;

    private readonly Host _host = new();
    private RobustIntegrationTest.ServerIntegrationInstance _server = default!;
    private IEntityManager _entMan = default!;
    private IGameTiming _timing = default!;
    private PvsSystem _pvs = default!;
    private IServerGameStateManager _stateManager = default!;
    private SharedTransformSystem _xforms = default!;
    private ICommonSession[] _sessions = default!;
    private EntityUid _grid;
    private NetEntity _gridNet;
    private readonly List<EntityUid> _entities = new();
    private readonly Random _random = new(1226);

    [Params(150)]
    public int Players;

    [Params(100_000)]
    public int Entities;

    /// <summary>Entities that change each tick.</summary>
    [Params(300)]
    public int Changes;

    /// <summary>Entities under the grid that the evicted player holds.</summary>
    [Params(5000)]
    public int Held;

    [GlobalSetup]
    public void GlobalSetup() => Setup().GetAwaiter().GetResult();

    private async Task Setup()
    {
        var options = new RobustIntegrationTest.ServerIntegrationOptions();
        options.CVarOverrides[CVars.NetPVS.Name] = "true";
        _server = _host.Start(options);
        await _server.WaitIdleAsync();

        _entMan = _server.EntMan;
        _timing = _server.Timing;
        _pvs = _server.System<PvsSystem>();
        _stateManager = _server.ResolveDependency<IServerGameStateManager>();
        _xforms = _server.System<SharedTransformSystem>();
        _sessions = await _server.AddDummySessions(Players);

        await _server.WaitPost(() =>
        {
            var maps = _server.System<SharedMapSystem>();
            var map = maps.CreateMap();

            for (var i = 0; i < SmallGrids; i++)
            {
                var small = maps.CreateGridEntity(map);
                maps.SetTile(small, Vector2i.Zero, new Tile(1));
                _xforms.SetWorldPosition(small.Owner, new Vector2(1000 + i % 50 * 20, i / 50 * 20));
                _entMan.SpawnAttachedTo(null, new EntityCoordinates(small.Owner, new Vector2(0.5f, 0.5f)));
            }

            var grid = maps.CreateGridEntity(map);
            _grid = grid.Owner;
            _gridNet = _entMan.GetNetEntity(_grid);
            var tiles = new List<(Vector2i, Tile)>();
            for (var x = 0; x < GridSize; x++)
            {
                for (var y = 0; y < GridSize; y++)
                {
                    tiles.Add((new Vector2i(x, y), new Tile(1)));
                }
            }

            maps.SetTiles(grid.Owner, grid.Comp, tiles);
            _server.System<PvsOverrideSystem>().SetRangeLimited(_grid, true);

            // One in three holds something.
            var parent = EntityUid.Invalid;
            for (var i = 0; i < Entities; i++)
            {
                var uid = i % 3 == 2
                    ? _entMan.SpawnAttachedTo(null, new EntityCoordinates(parent, Vector2.Zero))
                    : _entMan.SpawnAttachedTo(null, new EntityCoordinates(_grid, RandomPosition()));
                parent = uid;
                _entities.Add(uid);
            }

            foreach (var session in _sessions)
            {
                var player = _entMan.SpawnAttachedTo(null, new EntityCoordinates(_grid, RandomPosition()));
                _server.PlayerMan.SetAttachedEntity(session, player);
                _server.PlayerMan.JoinGame(session);
            }
        });

        await _server.WaitRunTicks(5);

        // Until everyone has what they can see.
        await _server.WaitPost(() =>
        {
            for (var i = 0; i < 100; i++)
            {
                Tick();
            }
        });
    }

    private Vector2 RandomPosition()
    {
        return new Vector2(_random.NextSingle(), _random.NextSingle()) * (GridSize - 1);
    }

    private void Tick()
    {
        _timing.CurTick += 1;

        for (var i = 0; i < Changes; i++)
        {
            var uid = _entities[_random.Next(_entities.Count)];
            var xform = _entMan.GetComponent<TransformComponent>(uid);
            if (xform.ParentUid == _grid)
                _xforms.SetLocalPosition(uid, RandomPosition(), xform);
        }

        _pvs.SendGameStates(_sessions);
    }

    /// <summary>One game state update for everyone.</summary>
    [Benchmark]
    public void SteadyTick()
    {
        _server.WaitPost(Tick).GetAwaiter().GetResult();
    }

    /// <summary>
    /// One player's state from nothing, with all of the small grids or as many as net.pvs_forced_budget allows.
    /// </summary>
    [Benchmark]
    public void FullState()
    {
        _server.WaitPost(() =>
        {
            var session = _pvs.PlayerData[_sessions[0]];
            session.FullStateRequestCooldownEnd = default;
            session.FullStates = 0;
            _stateManager.ClientRequestFull?.Invoke(_sessions[0], _timing.CurTick, null);
            _timing.CurTick += 1;
            _pvs.SendGameStates([_sessions[0]]);
        }).GetAwaiter().GetResult();
    }

    /// <summary>One player leaves the grid's view, so everything the client holds under it is evicted.</summary>
    [Benchmark]
    public int EvictGrid()
    {
        var count = 0;
        _server.WaitPost(() =>
        {
            var session = _pvs.PlayerData[_sessions[0]];
            var step = Math.Max(1, _entities.Count / Held);
            for (var i = 0; i < _entities.Count; i += step)
            {
                var index = _entMan.GetComponent<MetaDataComponent>(_entities[i]).PvsData;
                session.DataMemory.GetRef(index.Index).LastSeen = new GameTick(1);
            }

            session.Evicted.Clear();
            session.EvictedRoots.Add(_gridNet);
            _pvs.EvictRootDescendants(session);
            count = session.Evicted.Count;
            session.Evicted.Clear();
        }).GetAwaiter().GetResult();
        return count;
    }

    private sealed class Host : RobustIntegrationTest
    {
        public ServerIntegrationInstance Start(ServerIntegrationOptions options)
        {
            options.Pool = false;
            return StartServer(options);
        }
    }
}