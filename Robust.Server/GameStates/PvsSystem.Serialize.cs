using System;
using System.Threading.Tasks;
using Prometheus;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.IoC;
using Robust.Shared.Log;
using Robust.Shared.Player;
using Robust.Shared.Serialization;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

internal sealed partial class PvsSystem
{
    [Dependency] private IRobustSerializer _serializer = default!;

    /// <summary>
    /// Get and serialize <see cref="GameState"/> objects for each player. Compressing & sending the states is done later.
    /// </summary>
    private void SerializeStates()
    {
        using var _ = Histogram.WithLabels("Serialize States").NewTimer();
        _oldestAck = GameTick.MaxValue.Value;

        // Lupine: caller-runs loop, longest session first; see PvsSystem.MainThread.cs.
        if (_claimSerialize)
        {
            SerializeStatesClaimed();
            return;
        }

        var opts = new ParallelOptions {MaxDegreeOfParallelism = _parallelMgr.ParallelProcessCount};
        Parallel.For(-1, _sessions.Length, opts, SerializeState);
    }

    /// <summary>
    /// Get and serialize a <see cref="GameState"/> for a single session (or update the current replay).
    /// </summary>
    private void SerializeState(int i)
    {
        try
        {
            var guid = i >= 0 ? _sessions[i].Session.UserId.UserId : default;
            ServerGameStateManager.PvsEventSource.Log.WorkStart(_gameTiming.CurTick.Value, i, guid);

            if (i >= 0)
                SerializeSessionState(_sessions[i]);
            else
                _replay.Update();

            ServerGameStateManager.PvsEventSource.Log.WorkStop(_gameTiming.CurTick.Value, i, guid);
        }
        catch (Exception e) // Catch EVERY exception
        {
            var source = i >= 0 ? _sessions[i].Session.ToString() : "replays";
            Log.Log(LogLevel.Error, e, $"Caught exception while serializing game state for {source}.");
            if (i >= 0)
                OnSessionStateFailed(_sessions[i]); // Lupine
#if !EXCEPTION_TOLERANCE
            throw;
#endif
        }
    }

    /// <summary>
    /// Get and serialize a <see cref="GameState"/> for a single session.
    /// </summary>
    private void SerializeSessionState(PvsSession data)
    {
        // Lupine: take out what the client held under the roots that the last leave job evicted.
        if (CullingEnabled)
            EvictRootDescendants(data);

        // Lupine: a state without part of the view would tell the client that it is gone. Logged by PvsGatherJob.
        if (data.GatherFailed)
        {
            data.GatherFailed = false;
            OnSessionStateFailed(data);
            return;
        }

        var timer = StartTimer(); // Lupine: session metrics
        var state = ComputeSessionState(data);
        StopTimer(BuildPhase, timer); // Lupine
        RecordBuiltState(data); // Lupine
        DebugTools.AssertEqual(data.StateStream, null);

        // PVS benchmarks use dummy sessions.
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (data.Session.Channel is not DummyChannel)
        {
            timer = StartTimer(); // Lupine
            data.StateStream = RobustMemoryManager.GetMemoryStream();
            _serializer.SerializeDirect(data.StateStream, state);
            StopTimer(SerializePhase, timer); // Lupine
        }

        // Lupine: only once nothing can fail any more; OnSessionStateFailed has its own rule.
        InterlockedHelper.Min(ref _oldestAck, data.FromTick.Value);

        RecordTrafficStats(state, data.StateStream); // Wolfgate: net stats

        ClearSessionState(data);
        data.ForceDropped.Clear(); // Lupine

        // Lupine: kept if it is too old to be used, until ResyncFailedSessions gets to this session.
        if (data.RequestedFull || !IsLeaveListLost(data))
            data.LeaveFrom = GameTick.Zero;
    }
}
