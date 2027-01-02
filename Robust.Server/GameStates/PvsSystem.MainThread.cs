using System;
using System.Collections.Generic;
using Prometheus;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.Log;
using Robust.Shared.Threading;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Robust.Server.GameStates;

// Lupine: shorter main-thread waits in the game-state update. Each part sits behind its own cvar and gives the same
// states as before; only scheduling changes.
//
// - net.pvs_claim_serialize: sessions are built and serialised through ParallelManager's caller-runs loop instead of
//   Parallel.For, most expensive session (by last tick's cost) first. Parallel.For's helpers start one after another
//   from parked threads, and the game thread then waits for the last of them; the claiming loop queues every helper
//   at once, the game thread works alongside them, and a slow session no longer starts last.
//   robust_parallel_caller_wait{job="PvsSystem.PvsSerializeJob"} is the game thread's wait at the end.
// - net.pvs_parallel_gather: each session gathers its visible chunks on a worker, then a serial merge queues each
//   chunk for this tick's update once, as the serial loop did. The gather only reads transforms, the map's grid tree
//   and the chunk tables.
// - net.pvs_chunk_caller_runs: the dirty-chunk job runs through the caller-runs loop after the serial clean-chunk and
//   override work, instead of being queued behind the ack batches while the game thread waited.
internal sealed partial class PvsSystem
{
    private bool _claimSerialize;
    private bool _parallelGather;
    private bool _chunkCallerRuns;

    private PvsSerializeJob _serializeJob;
    private PvsGatherJob _gatherJob;
    private int[] _serializeOrder = Array.Empty<int>();
    private SessionCostComparer _costComparer = default!;

    private static readonly Histogram SlowestSession = Metrics.CreateHistogram(
        "robust_pvs_slowest_session_seconds",
        "Build and serialise time of the slowest session each tick",
        new HistogramConfiguration { Buckets = Histogram.ExponentialBuckets(0.000_05, 1.6, 20) });

    private void InitializeMainThread()
    {
        _serializeJob = new PvsSerializeJob(this);
        _gatherJob = new PvsGatherJob(this);
        _costComparer = new SessionCostComparer(this);

        Subs.CVar(_configManager, CVars.NetPvsClaimSerialize, v => _claimSerialize = v, true);
        Subs.CVar(_configManager, CVars.NetPvsParallelGather, v => _parallelGather = v, true);
        Subs.CVar(_configManager, CVars.NetPvsChunkCallerRuns, v => _chunkCallerRuns = v, true);
        Subs.CVar(_configManager, CVars.NetPvsSessionForceDelta, OnSessionForceDeltaChanged, true);
    }

    /// <summary>
    /// Builds and serialises every session's state (and the replay's, index -1) through the caller-runs loop,
    /// longest first.
    /// </summary>
    private void SerializeStatesClaimed()
    {
        var count = _sessions.Length + 1;
        if (_serializeOrder.Length != count)
            _serializeOrder = new int[count];

        // The replay first: when recording it builds a state over every dirty entity.
        _serializeOrder[0] = -1;
        for (var i = 0; i < _sessions.Length; i++)
        {
            _serializeOrder[i + 1] = i;
        }

        Array.Sort(_serializeOrder, 1, _sessions.Length, _costComparer);

        _parallelMgr.ProcessNow(_serializeJob, count);

        PvsSession? slowest = null;
        foreach (var session in _sessions)
        {
            if (slowest == null || session.SerializeCost > slowest.SerializeCost)
                slowest = session;
        }

        SlowestSession.Observe(Stopwatch.GetElapsedTime(0, slowest?.SerializeCost ?? 0).TotalSeconds);
        if (slowest != null)
            RecordSlowestSession(slowest);
    }

    /// <summary>
    /// Gathers each session's visible chunks on workers, then queues each chunk for this tick's update once.
    /// </summary>
    private void GatherVisibleChunksParallel()
    {
        _parallelMgr.ProcessNow(_gatherJob, _sessions.Length);

        foreach (var session in _sessions)
        {
            foreach (var chunk in session.ChunkSet)
            {
                QueueChunkUpdate(chunk);
            }
        }
    }

    private void GatherSessionChunks(PvsSession session)
    {
        session.Chunks.Clear();
        session.ChunkSet.Clear();
        session.ViewGrids.Clear();
        GetSessionViewers(session);

        foreach (var eye in session.Viewers)
        {
            GetVisibleChunks(eye, session.ChunkSet, session.ViewGrids, session.GridScratch, queue: false);
        }
    }

    private record struct PvsSerializeJob(PvsSystem _pvs) : IParallelRobustJob
    {
        public int BatchSize => 1;
        private PvsSystem _pvs = _pvs;

        public void Execute(int index)
        {
            var sessionIndex = _pvs._serializeOrder[index];
            if (sessionIndex < 0)
            {
                _pvs.SerializeState(sessionIndex);
                return;
            }

            var start = Stopwatch.GetTimestamp();
            _pvs.SerializeState(sessionIndex);
            _pvs._sessions[sessionIndex].SerializeCost = Stopwatch.GetTimestamp() - start;
        }
    }

    private record struct PvsGatherJob(PvsSystem _pvs) : IParallelRobustJob
    {
        public int BatchSize => 2;
        private PvsSystem _pvs = _pvs;

        public void Execute(int index)
        {
            var session = _pvs._sessions[index];

            // One batch gathers for two sessions, so a throw would take the other one's view along.
            try
            {
                _pvs.GatherSessionChunks(session);
            }
            catch (Exception e)
            {
                // No state is built from half a view; see SerializeSessionState.
                session.GatherFailed = true;
                _pvs.Log.Log(LogLevel.Error, e, $"Caught exception while gathering chunks for {session.Session}.");
            }
        }
    }

    /// <summary>Orders session indices by last tick's cost, most expensive first.</summary>
    private sealed class SessionCostComparer(PvsSystem pvs) : IComparer<int>
    {
        public int Compare(int x, int y)
        {
            return pvs._sessions[y].SerializeCost.CompareTo(pvs._sessions[x].SerializeCost);
        }
    }
}
