using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Prometheus;
using Robust.Shared.Enums;
using Robust.Shared.GameObjects;
using Robust.Shared.Log;
using Robust.Shared.Player;
using Robust.Shared.Threading;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

// This partial class contains code relating to acknowledging game states received by clients.
internal sealed partial class PvsSystem
{
    /// <summary>
    ///     Invoked when a client ack message is received. Queues up for processing in parallel prior to sending game
    ///     state data.
    /// </summary>
    internal void OnClientAck(ICommonSession session, GameTick ackedTick)
    {
        DebugTools.Assert(ackedTick < _gameTiming.CurTick);
        if (!PlayerData.TryGetValue(session, out var sessionData))
            return;

        // Lupine: before the check below, which drops every ack older than a state that was sent reliably.
        if (ackedTick > sessionData.LastClientAck)
        {
            sessionData.LastClientAck = ackedTick;
            sessionData.AckWaitStart = _gameTiming.CurTick.Value; // See PvsSystem.AckGuard.cs.
        }

        // Lupine: no lock. The send job no longer writes LastReceivedAck; it leaves a reliable send in ReliableAck,
        // which ProcessQueuedAcks merges in once that job is done.
        if (ackedTick <= sessionData.LastReceivedAck)
            return;

        sessionData.LastReceivedAck = ackedTick;
        sessionData.AckPending = true;
    }

    /// <summary>
    ///     Processes queued client acks in parallel
    /// </summary>
    private WaitHandle? ProcessQueuedAcks()
    {
        // ProcessDisconnections has already waited for the send job, and this runs on the game thread too.
        _toAck.Clear();

        foreach (var session in PlayerData.Values)
        {
            // Lupine: a reliable send counts as an ack of its tick. Taking the later of the two is what the old lock
            // gave: a send sets the newest tick, and a client ack older than it was dropped.
            if (session.ReliableAck != GameTick.Zero)
            {
                if (session.ReliableAck > session.LastReceivedAck)
                    session.LastReceivedAck = session.ReliableAck;

                session.ReliableAck = GameTick.Zero;
                session.AckPending = true;
            }

            if (!session.AckPending)
                continue;

            session.AckPending = false;
            if (session.Session.Status != SessionStatus.Disconnected)
                _toAck.Add(session);
        }

        if (_toAck.Count == 0)
            return null;

        if (!_async)
        {
            using var _= Histogram.WithLabels("Process Acks").NewTimer();
            _parallelManager.ProcessNow(_ackJob, _ackJob.Count);
            return null;
        }

        return _parallelManager.Process(_ackJob, _ackJob.Count);
    }

    private record struct PvsAckJob(PvsSystem _pvs) : IParallelRobustJob
    {
        public int BatchSize => 2;
        private PvsSystem _pvs = _pvs;
        public int Count => _pvs._toAck.Count;

        public void Execute(int index)
        {
            try
            {
                var timer = _pvs.StartTimer(); // Lupine: session metrics
                _pvs.ProcessQueuedAck(_pvs._toAck[index]);
                StopTimer(AckPhase, timer); // Lupine
            }
            catch (Exception e)
            {
                _pvs.Log.Log(LogLevel.Error, e, $"Caught exception while processing PVS acks.");
            }
        }
    }

    private record struct PvsChunkJob(PvsSystem _pvs) : IParallelRobustJob
    {
        public int BatchSize => 2;
        private PvsSystem _pvs = _pvs;
        public int Count => _pvs._dirtyChunks.Count;

        public void Execute(int index)
        {
            try
            {
                _pvs.UpdateDirtyChunks(index);
            }
            catch (Exception e)
            {
                // Lupine: limited, as it is tried again every tick.
                var chunk = _pvs._dirtyChunks[index];
                if (_pvs._chunkErrorLimit.ShouldLog(_pvs.Log, _pvs._gameTiming.RealTime, chunk.Location))
                    _pvs.Log.Log(LogLevel.Error, e, $"Caught exception while updating dirty PVS chunk {chunk}.");
            }
        }
    }

    /// <summary>
    ///     Process a given client's queued ack.
    /// </summary>
    private void ProcessQueuedAck(PvsSession session)
    {
        var ackedTick = session.LastReceivedAck;
        List<PvsIndex>? ackedEnts = null;

        if (session.Overflow != null && session.Overflow.Value.Tick <= ackedTick)
        {
            var (overflowTick, overflowEnts) = session.Overflow.Value;
            session.Overflow = null;

            // Even though the acked tick might be newer, we have no guarantee that the client received the cached tick,
            // so discard it unless they happen to be equal.
            if (overflowTick != ackedTick)
            {
                _entDataListPool.Return(overflowEnts);
                DebugTools.Assert(!session.PreviouslySent.Values.Contains(overflowEnts));
            }
            else
            {
                ackedEnts = overflowEnts;
            }
        }

        // Lupine: also after discarding an overflow state, where upstream returns. The acked tick can still be in the
        // history, and for a forced reliable send it always is. Dropping that ack left every entity in view unacked,
        // so each later state held all of them in full and a client that fell behind could not catch up.
        if (ackedEnts == null && !session.PreviouslySent.TryGetValue(ackedTick, out ackedEnts))
        {
            // Lupine: session metrics. Older than the history (SentHistorySize ticks) unless already processed.
            if (ackedTick.Value + (uint) SentHistorySize < _gameTiming.CurTick.Value)
                CountMissedAck();
            return;
        }

        CountEntities(AckedEntities, ackedEnts.Count); // Lupine: session metrics
        foreach (ref var intPtr in CollectionsMarshal.AsSpan(ackedEnts))
        {
            ref var data = ref session.DataMemory.GetRef(intPtr.Index);

            // Evicted since this state was sent: the client is deleting it, so there is nothing to ack.
            if (data.LastSeen == GameTick.Zero)
                continue;

            DebugTools.Assert(data.LastSeen >= ackedTick); // LastSent may equal ackedTick if the packet was sent reliably.
            data.EntityLastAcked = ackedTick;
        }

        // The client acked a tick. If they requested a full state, this ack happened some time after that, so we can safely set this to false
        session.RequestedFull = false;
    }
}
