using System;
using Prometheus;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.Network.Messages;
using Robust.Shared.Timing;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Robust.Server.GameStates;

// Lupine: per-session PVS costs, timed on whichever thread does the work. robust_game_state_update_usage times the ack,
// leave and send jobs only with net.pvs_async off, and times session builds as wall time across workers; these
// counters add up thread time per phase (a stopwatch on the worker, so preemption and lock waits count), and a rate
// divided by the player count is the cost per player. Entity counts by kind give the slope of each phase against what
// it walks. The ack lag is how far each state's base tick trails, which a reliable send also advances.
internal sealed partial class PvsSystem
{
    private static readonly Counter SessionSeconds = Metrics.CreateCounter(
        "robust_pvs_session_seconds_total",
        "Thread time spent on PVS work for single sessions, by phase",
        new CounterConfiguration { LabelNames = new[] { "phase" } });

    private static readonly Counter SessionEntities = Metrics.CreateCounter(
        "robust_pvs_session_entities_total",
        "Entities handled for single sessions, summed over sessions and ticks, by kind",
        new CounterConfiguration { LabelNames = new[] { "kind" } });

    private static readonly Histogram AckLag = Metrics.CreateHistogram(
        "robust_pvs_ack_lag_ticks",
        "Ticks between the state being built and its base tick (the last ack or reliable send), per session per tick",
        // Up to net.force_ack_threshold's default of 60, past which states go reliably.
        new HistogramConfiguration { Buckets = Histogram.LinearBuckets(1, 1, 60) });

    private static readonly Histogram ClientAckAge = Metrics.CreateHistogram(
        "robust_pvs_client_ack_age_ticks",
        "Ticks between now and the newest tick the client itself acked, per session per tick: its round trip and state buffer, and any time its states are held up",
        new HistogramConfiguration { Buckets = new double[] { 1, 2, 3, 4, 5, 6, 8, 10, 12, 15, 20, 25, 30, 45, 60, 90, 150, 300, 900 } });

    private static readonly Counter AckMissed = Metrics.CreateCounter(
        "robust_pvs_ack_missed_total",
        "Acks of a tick no longer in the sent history, which leave the entities sent since unacked");

    private static readonly Counter FullStates = Metrics.CreateCounter(
        "robust_pvs_full_states_total",
        "Game states built from tick zero (joins and full-state requests)");

    private static readonly Counter StatesSent = Metrics.CreateCounter(
        "robust_pvs_states_sent_total",
        "Game states sent, by delivery (net.pvs_reliable_size)",
        new CounterConfiguration { LabelNames = new[] { "delivery" } });

    private static readonly Counter StateBytesSent = Metrics.CreateCounter(
        "robust_pvs_state_bytes_total",
        "Compressed game state bytes sent, by delivery (net.pvs_reliable_size)",
        new CounterConfiguration { LabelNames = new[] { "delivery" } });

    private static readonly Counter.Child ReliableStates = StatesSent.WithLabels("reliable");
    private static readonly Counter.Child UnreliableStates = StatesSent.WithLabels("unreliable");
    private static readonly Counter.Child ReliableStateBytes = StateBytesSent.WithLabels("reliable");
    private static readonly Counter.Child UnreliableStateBytes = StateBytesSent.WithLabels("unreliable");

    private static readonly Counter SessionAllocated = Metrics.CreateCounter(
        "robust_pvs_session_allocated_bytes_total",
        "Bytes the PVS work for single sessions allocated, by phase, during sampled ticks (divide by robust_allocation_sampled_ticks_total)",
        new CounterConfiguration { LabelNames = new[] { "phase" } });

    private static readonly SessionPhase BuildPhase = new("build");
    private static readonly SessionPhase SerializePhase = new("serialize");
    private static readonly SessionPhase AckPhase = new("ack");
    private static readonly SessionPhase LeavePhase = new("leave");
    private static readonly SessionPhase SendPhase = new("send");

    private static readonly Counter.Child InViewEntities = SessionEntities.WithLabels("in_view");
    private static readonly Counter.Child StateEntities = SessionEntities.WithLabels("states");
    private static readonly Counter.Child EnteringEntities = SessionEntities.WithLabels("entering");
    private static readonly Counter.Child NewEntities = SessionEntities.WithLabels("new");
    private static readonly Counter.Child DeletionEntities = SessionEntities.WithLabels("deletions");
    private static readonly Counter.Child AckedEntities = SessionEntities.WithLabels("acked");
    private static readonly Counter.Child LeaveWalkedEntities = SessionEntities.WithLabels("leave_walked");

    private bool _sessionMetrics;

    private void OnSessionMetricsChanged(bool value) => _sessionMetrics = value;

    /// <summary>
    /// Whether this tick's allocations are counted, its ack, leave and send jobs included. Only changed once last
    /// tick's jobs are done. See <see cref="CVars.MetricsAllocationSampleInterval"/>.
    /// </summary>
    private bool _sampleAllocations;

    private void UpdateAllocationSampling()
    {
        _sampleAllocations = EntityManager.EntitySysManager is EntitySystemManager { SampleAllocations: true };
    }

    /// <summary>The start of a phase for <see cref="StopTimer"/>; its times are 0 while they aren't wanted.</summary>
    private (long Time, long Allocated) StartTimer()
    {
        return (_sessionMetrics ? Stopwatch.GetTimestamp() : 0,
            _sampleAllocations ? GC.GetAllocatedBytesForCurrentThread() : -1);
    }

    /// <summary>Ends a phase and gives the stopwatch ticks it took, 0 while times aren't wanted.</summary>
    private static long StopTimer(SessionPhase phase, (long Time, long Allocated) start)
    {
        var elapsed = 0L;
        if (start.Time != 0)
        {
            elapsed = Stopwatch.GetTimestamp() - start.Time;
            phase.Seconds.Inc(Stopwatch.GetElapsedTime(0, elapsed).TotalSeconds);
        }

        if (start.Allocated >= 0)
            phase.Allocated.Inc(GC.GetAllocatedBytesForCurrentThread() - start.Allocated);

        return elapsed;
    }

    private sealed class SessionPhase(string name)
    {
        public readonly Counter.Child Seconds = SessionSeconds.WithLabels(name);
        public readonly Counter.Child Allocated = SessionAllocated.WithLabels(name);
    }

    private void CountEntities(Counter.Child counter, int count)
    {
        if (_sessionMetrics && count > 0)
            counter.Inc(count);
    }

    /// <summary>What a built state holds. Runs on the session's thread before its lists are cleared.</summary>
    private void RecordBuiltState(PvsSession session, long buildTime)
    {
        if (!_sessionMetrics)
            return;

        // Every tick and not per ack, so a client that has stopped acking keeps counting.
        var tick = _gameTiming.CurTick;
        if (session.LastClientAck != GameTick.Zero)
            ClientAckAge.Observe(tick.Value - session.LastClientAck.Value);

        var built = new PvsBuiltState
        {
            Tick = tick,
            Full = session.FromTick == GameTick.Zero,
            States = session.States.Count,
            BuildTime = buildTime,
        };
        StateEntities.Inc(built.States);
        DeletionEntities.Inc(session.Deletions.Count);

        // The budget is only reset and counted on the culled path.
        if (CullingEnabled && !session.DisableCulling)
        {
            built.InView = session.PreviouslySent.TryGetValue(tick, out var sent) ? sent.Count : 0;
            built.Entering = session.Budget.EnterCount;
            built.New = session.Budget.NewCount;
            EnteringEntities.Inc(built.Entering);
            NewEntities.Inc(built.New);
            SampleView(session);
        }

        session.Built = built;
        if (built.Full)
            FullStates.Inc();
        else
            AckLag.Observe(tick.Value - session.FromTick.Value);
    }

    /// <summary>Counts a state the network manager wrote and sent, by delivery.</summary>
    private void CountSentState(MsgState msg)
    {
        if (!_sessionMetrics || !msg.HasWritten)
            return;

        var reliable = msg.ShouldSendReliably();
        (reliable ? ReliableStates : UnreliableStates).Inc();
        (reliable ? ReliableStateBytes : UnreliableStateBytes).Inc(msg.MsgSize);
    }

    private void CountMissedAck()
    {
        if (_sessionMetrics)
            AckMissed.Inc();
    }

    /// <summary>For tests: CPU seconds recorded for a phase so far.</summary>
    internal static double SessionSecondsRecorded(string phase) => SessionSeconds.WithLabels(phase).Value;

    /// <summary>For tests: bytes counted for a phase so far.</summary>
    internal static double SessionBytesAllocated(string phase) => SessionAllocated.WithLabels(phase).Value;

    /// <summary>For tests: entities counted for a kind so far.</summary>
    internal static double SessionEntitiesCounted(string kind) => SessionEntities.WithLabels(kind).Value;

    /// <summary>For tests: client ack age samples recorded so far.</summary>
    internal static long ClientAckAgeSamples => ClientAckAge.Count;

    /// <summary>For tests: ack lag samples recorded so far.</summary>
    internal static long AckLagSamples => AckLag.Count;
}
