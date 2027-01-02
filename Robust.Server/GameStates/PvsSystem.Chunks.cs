using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Prometheus;
using Robust.Shared.Enums;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Log;
using Robust.Shared.Map.Components;
using Robust.Shared.Map.Enumerators;
using Robust.Shared.Maths;
using Robust.Shared.Player;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

// Partial class for handling PVS chunks.
internal sealed partial class PvsSystem
{
    public const float ChunkSize = ChunkEntitySystem.ChunkSize;

    private readonly Dictionary<PvsChunkLocation, PvsChunk> _chunks = new();
    private readonly List<PvsChunk> _dirtyChunks = new(64);
    private readonly List<PvsChunk> _cleanChunks = new(64);

    /// <summary>
    /// Lookup of every chunk entity uid to its corresponding pvschunklocation.
    /// </summary>
    private readonly Dictionary<EntityUid, PvsChunkLocation> _chunkEntityLocations = new();

    // Store chunks grouped by the root node, for when maps/grids get deleted.
    private readonly Dictionary<EntityUid, HashSet<PvsChunkLocation>> _chunkSets = new();

    private List<Entity<MapGridComponent>> _grids = new();

    /// <summary>Lupine: a chunk that can't be updated is tried again every tick.</summary>
    private readonly WindowedLogLimit<PvsChunkLocation> _chunkErrorLimit = new("chunk update errors");

    /// <summary>Lupine: see <see cref="LogDeadEntities"/>.</summary>
    private readonly HashSet<EntityUid> _loggedDeadEntities = new();

    /// <summary>
    /// Lupine: chunks have been queued and not all updated yet. Still set at the start of a tick when an exception cut
    /// the last one short.
    /// </summary>
    private bool _chunksQueued;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector2i GetChunkIndices(Vector2 coordinates) => (coordinates / ChunkSize).Floored();

    /// <summary>
    /// Iterate over all visible chunks and, if necessary, re-construct their list of entities.
    /// </summary>
    private void UpdateDirtyChunks(int index)
    {
        var chunk = _dirtyChunks[index];
        DebugTools.Assert(chunk.Dirty);
        DebugTools.Assert(chunk.UpdateQueued);

        // Lupine: whatever goes wrong, the chunk can be queued again next tick, and what was filled in before the
        // failure isn't sent. A chunk left queued was skipped from then on, so its area was missing for every player.
        try
        {
            chunk.PopulateContents(_metaQuery, _xformQuery);
            chunk.Populated = _gameTiming.CurTick;
            if (chunk.Dead.Count != 0)
                LogDeadEntities(chunk);

            UpdateChunkPosition(chunk);
        }
        finally
        {
            chunk.UpdateQueued = false;
            if (chunk.Dirty)
                chunk.ClearContents();
        }
    }

    /// <summary>
    /// Lupine: logs the entities that were left out of a chunk, each once. Runs on the chunk job's threads.
    /// </summary>
    private void LogDeadEntities(PvsChunk chunk)
    {
        foreach (var uid in chunk.Dead)
        {
            lock (_loggedDeadEntities)
            {
                if (!_loggedDeadEntities.Add(uid))
                    continue;
            }

            Log.Error($"Left a deleted or terminating entity out of PVS chunk {chunk}: {ToPrettyString(uid)}");
        }
    }

    private void UpdateCleanChunks()
    {
        // Lupine: clean chunks come in discovery order, mostly grouped by grid, so reuse the last root's transform.
        (EntityUid Root, TransformComponent? Xform) last = default;
        foreach (var chunk in CollectionsMarshal.AsSpan(_cleanChunks))
        {
            UpdateChunkPosition(chunk, ref last);
        }
    }

    /// <summary>
    /// Update a chunk's world position. This is used to prioritize sending chunks that a closer to players.
    /// </summary>
    private void UpdateChunkPosition(PvsChunk chunk)
    {
        (EntityUid Root, TransformComponent? Xform) last = default;
        UpdateChunkPosition(chunk, ref last);
    }

    /// <summary>
    /// Lupine: <see cref="UpdateChunkPosition(PvsChunk)"/>, reusing <paramref name="last"/>'s transform when it is
    /// this chunk's root.
    /// </summary>
    private void UpdateChunkPosition(PvsChunk chunk, ref (EntityUid Root, TransformComponent? Xform) last)
    {
        if (chunk.Root.Comp == null
            || chunk.Map.Comp == null
            || chunk.Root.Comp.EntityLifeStage >= EntityLifeStage.Terminating
            || chunk.Map.Comp.EntityLifeStage >= EntityLifeStage.Terminating)
        {
            // Lupine: limited, as it is tried again every tick.
            if (_chunkErrorLimit.ShouldLog(Log, _gameTiming.RealTime, chunk.Location))
                Log.Error($"Encountered deleted root while updating pvs chunk positions. Root: {ToPrettyString(chunk.Root, chunk.Root)}. Map: {ToPrettyString(chunk.Map, chunk.Map)}" );
            chunk.UpdateQueued = false; // Lupine: so that it is tried again.
            return;
        }

        var xform = last.Xform != null && last.Root == chunk.Root.Owner ? last.Xform : Transform(chunk.Root);
        last = (chunk.Root.Owner, xform); // Lupine
        DebugTools.AssertEqual(chunk.Map.Owner, xform.MapUid);
        chunk.InvWorldMatrix = xform.InvLocalMatrix;
        var worldPos = Vector2.Transform(chunk.Centre, xform.LocalMatrix);
        chunk.Position = new(worldPos, xform.MapID);
        chunk.UpdateQueued = false;
    }

    /// <summary>
    /// Update the list of all currently visible chunks.
    /// </summary>
    internal void GetVisibleChunks()
    {
        using var _= Histogram.WithLabels("Get Chunks").NewTimer();

        if (_chunksQueued)
            UnqueueChunks(); // Lupine

        DebugTools.Assert(!_chunks.Values.Any(x=> x.UpdateQueued));
        _dirtyChunks.Clear();
        _cleanChunks.Clear();
        _chunksQueued = true; // Lupine

        // Lupine: sessions gather their chunks in parallel, then a serial merge queues them; see PvsSystem.MainThread.cs.
        if (_parallelGather)
        {
            GatherVisibleChunksParallel();
            return;
        }

        foreach (var session in _sessions)
        {
            session.Chunks.Clear();
            session.ChunkSet.Clear();
            session.ViewGrids.Clear(); // Lupine
            GetSessionViewers(session);

            foreach (var eye in session.Viewers)
            {
                GetVisibleChunks(eye, session.ChunkSet, session.ViewGrids);
            }
        }
        DebugTools.Assert(_dirtyChunks.ToHashSet().Count == _dirtyChunks.Count);
        DebugTools.Assert(_cleanChunks.ToHashSet().Count == _cleanChunks.Count);
    }

    /// <summary>
    /// Lupine: the last tick queued these chunks and then failed before updating them all. Lets them be queued again.
    /// </summary>
    private void UnqueueChunks()
    {
        foreach (var chunk in _dirtyChunks)
        {
            chunk.UpdateQueued = false;
        }

        foreach (var chunk in _cleanChunks)
        {
            chunk.UpdateQueued = false;
        }
    }

    /// <summary>
    /// Get the chunks visible to a single entity and add them to a player's set of visible chunks.
    /// </summary>
    /// <param name="viewGrids">Lupine: every grid near the viewer is added to this.</param>
    /// <param name="grids">Lupine: scratch list for nearby grids; a session's own when sessions run in parallel.</param>
    /// <param name="queue">Lupine: false when gathering in parallel; the chunks are queued in a serial merge.</param>
    private void GetVisibleChunks(Entity<TransformComponent, EyeComponent?> eye,
        HashSet<PvsChunk> chunks, HashSet<EntityUid> viewGrids, List<Entity<MapGridComponent>>? grids = null, bool queue = true)
    {
        var (viewPos, range, mapUid) = CalcViewBounds(eye);
        if (mapUid is not {} map)
            return;

        var mapChunkEnumerator = new ChunkIndicesEnumerator(viewPos, range, ChunkSize);
        while (mapChunkEnumerator.MoveNext(out var chunkIndices))
        {
            var loc = new PvsChunkLocation(map, chunkIndices.Value);
            AddVisibleChunk(loc, chunks, queue);
        }

        var gridList = grids ?? _grids; // Lupine
        gridList.Clear();
        var rangeVec = new Vector2(range, range);
        var box = new Box2(viewPos - rangeVec, viewPos + rangeVec);
        _maps.FindGridsIntersecting(map, box, ref gridList, approx: true, includeMap: false);

        foreach (var (grid, _) in gridList)
        {
            viewGrids.Add(grid); // Lupine

            if (!_chunkSets.TryGetValue(grid, out var gridChunks) || gridChunks.Count == 0)
                continue;

            var localPos = Vector2.Transform(viewPos, _transform.GetInvWorldMatrix(grid));
            var min = ((localPos - rangeVec) / ChunkSize).Floored();
            var max = ((localPos + rangeVec) / ChunkSize).Floored();

            // A grid with fewer chunks than the view has cells, such as an asteroid, is quicker to go through itself.
            if (gridChunks.Count < (long) (max.X - min.X + 1) * (max.Y - min.Y + 1))
            {
                foreach (var loc in gridChunks)
                {
                    if (loc.Indices.X >= min.X && loc.Indices.X <= max.X
                        && loc.Indices.Y >= min.Y && loc.Indices.Y <= max.Y)
                        AddVisibleChunk(loc, chunks, queue);
                }

                continue;
            }

            var gridChunkEnumerator = new ChunkIndicesEnumerator(localPos, range, ChunkSize);
            while (gridChunkEnumerator.MoveNext(out var gridChunkIndices))
            {
                AddVisibleChunk(new PvsChunkLocation(grid, gridChunkIndices.Value), chunks, queue);
            }
        }
    }

    /// <summary>
    /// Add a chunk, if it exists, to a player's set of visible chunks, and queue it for this tick's update.
    /// </summary>
    private void AddVisibleChunk(PvsChunkLocation location, HashSet<PvsChunk> chunks, bool queue = true)
    {
        if (!_chunks.TryGetValue(location, out var chunk))
            return;

        chunks.Add(chunk);
        if (!queue) // Lupine: parallel gathering queues in the serial merge.
            return;

        QueueChunkUpdate(chunk);
    }

    /// <summary>Queue a visible chunk for this tick's update, once.</summary>
    private void QueueChunkUpdate(PvsChunk chunk)
    {
        if (chunk.UpdateQueued)
            return;

        chunk.UpdateQueued = true;
        if (chunk.Dirty)
            _dirtyChunks.Add(chunk);
        else
            _cleanChunks.Add(chunk);
    }

    /// <summary>
    /// Get all viewers for a given session. This is required to get a list of visible chunks.
    /// </summary>
    private void GetSessionViewers(PvsSession pvsSession)
    {
        var session = pvsSession.Session;
        if (session.Status != SessionStatus.InGame)
        {
            pvsSession.Viewers = Array.Empty<Entity<TransformComponent, EyeComponent?>>();
            return;
        }

        // The majority of players will have no view subscriptions
        if (session.ViewSubscriptions.Count == 0)
        {
            if (session.AttachedEntity is not {} attached)
            {
                pvsSession.Viewers = Array.Empty<Entity<TransformComponent, EyeComponent?>>();
                return;
            }

            Array.Resize(ref pvsSession.Viewers, 1);
            pvsSession.Viewers[0] = (attached, Transform(attached), _eyeQuery.CompOrNull(attached));
            return;
        }

        var count = session.ViewSubscriptions.Count;
        var i = 0;
        if (session.AttachedEntity is { } local)
        {
            if (!session.ViewSubscriptions.Contains(local))
                count += 1;

            Array.Resize(ref pvsSession.Viewers, count);

            // Attached entity is always the first viewer, to prioritize it and help reduce pop-in for the "main" eye.
            pvsSession.Viewers[i++] = (local, Transform(local), _eyeQuery.CompOrNull(local));
        }
        else
        {
            Array.Resize(ref pvsSession.Viewers, count);
        }

        foreach (var ent in session.ViewSubscriptions)
        {
            if (ent != session.AttachedEntity)
                pvsSession.Viewers[i++] =  (ent, Transform(ent), _eyeQuery.CompOrNull(ent));
        }

        DebugTools.AssertEqual(i, pvsSession.Viewers.Length);
    }

    internal void ProcessVisibleChunks()
    {
        using var _= Histogram.WithLabels("Update Chunks & Overrides").NewTimer();

        // Lupine: the queued job waited behind the ack batches while this thread idled; see PvsSystem.MainThread.cs.
        if (_chunkCallerRuns)
        {
            UpdateCleanChunks();
            CacheGlobalOverrides();
            _parallelMgr.ProcessNow(_chunkJob, _chunkJob.Count);
            _chunksQueued = false; // Lupine
            return;
        }

        var task = _parallelMgr.Process(_chunkJob, _chunkJob.Count);

        UpdateCleanChunks();
        CacheGlobalOverrides();

        task.WaitOne();
        _chunksQueued = false; // Lupine
    }

    /// <summary>
    /// Variant of <see cref="ProcessVisibleChunks"/> that isn't multithreaded.
    /// </summary>
    internal void ProcessVisibleChunksSequential()
    {
        for (var i = 0; i < _dirtyChunks.Count; i++)
        {
            UpdateDirtyChunks(i);
        }
        UpdateCleanChunks();
        CacheGlobalOverrides();
        _chunksQueued = false; // Lupine
    }

    /// <summary>
    /// Add an entity to the set of entities that are directly attached to a chunk and mark the chunk as dirty.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddEntityToChunk(EntityUid uid, MetaDataComponent meta, PvsChunkLocation location)
    {
        DebugTools.Assert(meta.EntityLifeStage < EntityLifeStage.Terminating);
        ref var chunk = ref CollectionsMarshal.GetValueRefOrAddDefault(_chunks, location, out var existing);
        if (!existing)
        {
            chunk = _chunkPool.Get();
            try
            {
                chunk.Initialize(location, _metaQuery, _xformQuery);
            }
            catch (Exception)
            {
                _chunks.Remove(location);
                throw;
            }
            _chunkSets.GetOrNew(location.Uid).Add(location);
        }

        chunk!.MarkDirty();
        chunk.Children.Add(uid);
        meta.LastPvsLocation = location;
    }

    /// <summary>
    /// Remove an entity from a chunk and mark it as dirty.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RemoveEntityFromChunk(EntityUid uid, MetaDataComponent meta)
    {
        if (meta.LastPvsLocation is not {} old)
            return;

        meta.LastPvsLocation = null;
        if (!_chunks.TryGetValue(old, out var chunk))
            return;

        chunk.MarkDirty();
        chunk.Children.Remove(uid);
        if (chunk.Children.Count > 0 || chunk.AttachedChunkEntity != null)
            return;

        _chunks.Remove(old);
        _chunkPool.Return(chunk);
        _chunkSets[old.Uid].Remove(old);
    }

    private void OnChunkEntityAdded(ref ChunkEntityAddedEvent ev)
    {
        AddChunkEntityToChunk(ev.Entity, ev.Root, ev.Chunk);
    }

    private void OnChunkEntityRemoved(ref ChunkEntityRemovedEvent ev)
    {
        RemoveChunkEntityFromChunk(ev.Entity);
    }

    private void AddChunkEntityToChunk(EntityUid uid, EntityUid root, Vector2i chunkIndices)
    {
        if (!_metaQuery.TryGetComponent(uid, out var meta))
            throw new ArgumentException($"Chunk entity {uid} does not have metadata.", nameof(uid));

        DebugTools.Assert(meta.EntityLifeStage < EntityLifeStage.Terminating);
        DebugTools.Assert(!_chunkEntityLocations.ContainsKey(uid));

        var location = new PvsChunkLocation(root, chunkIndices);
        AddChunkEntityToPvsChunk(uid, location);

        _chunkEntityLocations[uid] = location;
        _metadataMemory.GetRef(meta.PvsData.Index).IsChunkEntity = true;
    }

    private void AddChunkEntityToPvsChunk(EntityUid uid, PvsChunkLocation location)
    {
        ref var chunk = ref CollectionsMarshal.GetValueRefOrAddDefault(_chunks, location, out var existing);
        if (!existing)
        {
            chunk = _chunkPool.Get();
            try
            {
                chunk.Initialize(location, _metaQuery, _xformQuery);
            }
            catch (Exception)
            {
                _chunks.Remove(location);
                throw;
            }

            _chunkSets.GetOrNew(location.Uid).Add(location);
        }

        if (chunk!.AttachedChunkEntity is { } attached && attached != uid)
            throw new InvalidOperationException($"PVS chunk {location} already has chunk entity {ToPrettyString(attached)} attached while adding {ToPrettyString(uid)}.");

        chunk.MarkDirty();
        chunk.AttachedChunkEntity = uid;
    }

    private void RemoveChunkEntityFromChunk(EntityUid uid)
    {
        if (!_chunkEntityLocations.Remove(uid, out var location))
            return;

        if (_metaQuery.TryGetComponent(uid, out var meta) && meta.PvsData != PvsIndex.Invalid)
            _metadataMemory.GetRef(meta.PvsData.Index).IsChunkEntity = false;

        RemoveChunkEntityFromPvsChunk(uid, location);
    }

    private void RemoveChunkEntityFromPvsChunk(EntityUid uid, PvsChunkLocation old)
    {
        if (!_chunks.TryGetValue(old, out var chunk))
            return;

        if (chunk.AttachedChunkEntity != uid)
            return;

        chunk.MarkDirty();
        chunk.AttachedChunkEntity = null;
        if (chunk.Children.Count > 0)
            return;

        _chunks.Remove(old);
        _chunkPool.Return(chunk);
        if (_chunkSets.TryGetValue(old.Uid, out var locations))
            locations.Remove(old);
    }

    /// <summary>
    /// Mark a chunk as dirty.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void DirtyChunk(PvsChunkLocation location)
    {
        if (_chunks.TryGetValue(location, out var chunk))
            chunk.MarkDirty();
    }

    /// <summary>
    /// Mark all chunks as dirty.
    /// </summary>
    private void DirtyAllChunks()
    {
        foreach (var chunk in _chunks.Values)
        {
            chunk.MarkDirty();
        }
    }

    private void OnGridRemoved(GridRemovalEvent ev)
    {
        RemoveRoot(ev.EntityUid);
    }

    private void OnMapChanged(MapRemovedEvent ev)
    {
        RemoveRoot(ev.Uid);
    }

    private void RemoveRoot(EntityUid root)
    {
        if (!_chunkSets.Remove(root, out var locations))
        {
            DebugTools.Assert(_chunks.Values.All(x => x.Map.Owner != root && x.Root.Owner != root));
            return;
        }

        DebugTools.Assert(_chunks.Values.All(x => locations.Contains(x.Location) || x.Root.Owner != root));

        foreach (var loc in locations)
        {
            if (_chunks.Remove(loc, out var chunk))
            {
                if (chunk.AttachedChunkEntity is { } chunkEntity)
                {
                    if (_chunkEntityLocations.TryGetValue(chunkEntity, out var chunkLocation) &&
                        chunkLocation == loc)
                    {
                        _chunkEntityLocations.Remove(chunkEntity);
                    }

                    if (_metaQuery.TryGetComponent(chunkEntity, out var meta) && meta.PvsData != PvsIndex.Invalid)
                        _metadataMemory.GetRef(meta.PvsData.Index).IsChunkEntity = false;
                }

                _chunkPool.Return(chunk);
            }
        }
        DebugTools.Assert(_chunks.Values.All(x => x.Map.Owner != root && x.Root.Owner != root));
    }

    internal void GridParentChanged(Entity<TransformComponent, MetaDataComponent> grid)
    {
        _forceParentsVersion++; // Lupine: cached session force-send ancestors may change; PvsSystem.SessionForceDelta.cs

        if (!_chunkSets.TryGetValue(grid.Owner, out var locations))
        {
            DebugTools.Assert(_chunks.Values.All(x => x.Root.Owner != grid.Owner));
            return;
        }

        DebugTools.Assert(_chunks.Values.All(x => locations.Contains(x.Location) || x.Root.Owner != grid.Owner));
        if (grid.Comp1.MapUid is not { } map || !TryComp(map, out MetaDataComponent? meta))
        {
            if (grid.Comp1.MapUid != null && grid.Comp2.EntityLifeStage < EntityLifeStage.Terminating)
                Log.Error($"Grid {ToPrettyString(grid)} has no map?");
            RemoveRoot(grid.Owner);
            return;
        }

        var newMap = new Entity<MetaDataComponent>(map, meta);
        foreach (var loc in locations)
        {
            if (_chunks.TryGetValue(loc, out var chunk))
                chunk.Map = newMap;
        }
    }
}
