using System.Runtime.InteropServices;
using Prometheus;
using Robust.Shared.GameObjects;
using Robust.Shared.Network;
using Robust.Shared.Timing;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Robust.Server.GameStates;

// Lupine: what states spend their time on, counted while net.pvs_session_metrics is on.
//
// - robust_pvs_chunk_views_total and robust_pvs_chunk_view_entities_total: on one tick in ViewSampleInterval, every
//   chunk a session has in view is set against its view of the tick before. "kept" chunks were in view with the same
//   entities, "rebuilt" ones had an entity added or removed, and "entered" ones weren't in view or showed fewer or more
//   entities at their distance. Entities on kept chunks are "changed" if they were modified since the state's base tick.
//   The others are "unchanged": their state is looked for every tick and there is none.
// - robust_pvs_slowest_session_*: what the slowest state of each tick held, and its time by phase. Divided by
//   robust_pvs_slowest_session_seconds_count they compare with the average state of robust_pvs_session_*. One that takes
//   much longer with as much in view was waiting, not working.
internal sealed partial class PvsSystem
{
    /// <summary>One tick in this many is set against the tick before it.</summary>
    internal const uint ViewSampleInterval = 64;

    private static readonly Counter ChunkViews = Metrics.CreateCounter(
        "robust_pvs_chunk_views_total",
        "Chunks in view of sessions on sampled ticks, by what happened to them since the tick before",
        new CounterConfiguration { LabelNames = new[] { "kind" } });

    private static readonly Counter ChunkViewEntities = Metrics.CreateCounter(
        "robust_pvs_chunk_view_entities_total",
        "Entities on the chunks of robust_pvs_chunk_views_total, those on kept chunks by whether they changed",
        new CounterConfiguration { LabelNames = new[] { "kind" } });

    private static readonly Counter SlowestPhaseSeconds = Metrics.CreateCounter(
        "robust_pvs_slowest_session_phase_seconds_total",
        "Time the slowest session of each tick took, by phase",
        new CounterConfiguration { LabelNames = new[] { "phase" } });

    private static readonly Counter SlowestEntities = Metrics.CreateCounter(
        "robust_pvs_slowest_session_entities_total",
        "Entities handled for the slowest session of each tick, by kind",
        new CounterConfiguration { LabelNames = new[] { "kind" } });

    private static readonly Counter SlowestFull = Metrics.CreateCounter(
        "robust_pvs_slowest_session_full_total",
        "Ticks whose slowest session got a full state");

    private static readonly Counter SlowestRepeated = Metrics.CreateCounter(
        "robust_pvs_slowest_session_repeated_total",
        "Ticks whose slowest session was the slowest of the tick before as well");

    private static readonly Counter.Child KeptChunks = ChunkViews.WithLabels("kept");
    private static readonly Counter.Child RebuiltChunks = ChunkViews.WithLabels("rebuilt");
    private static readonly Counter.Child EnteredChunks = ChunkViews.WithLabels("entered");

    private static readonly Counter.Child UnchangedViewEntities = ChunkViewEntities.WithLabels("unchanged");
    private static readonly Counter.Child ChangedViewEntities = ChunkViewEntities.WithLabels("changed");
    private static readonly Counter.Child RebuiltViewEntities = ChunkViewEntities.WithLabels("rebuilt");
    private static readonly Counter.Child EnteredViewEntities = ChunkViewEntities.WithLabels("entered");

    private static readonly Counter.Child SlowestBuild = SlowestPhaseSeconds.WithLabels("build");
    private static readonly Counter.Child SlowestSerialize = SlowestPhaseSeconds.WithLabels("serialize");
    private static readonly Counter.Child SlowestInView = SlowestEntities.WithLabels("in_view");
    private static readonly Counter.Child SlowestStates = SlowestEntities.WithLabels("states");
    private static readonly Counter.Child SlowestEntering = SlowestEntities.WithLabels("entering");
    private static readonly Counter.Child SlowestNew = SlowestEntities.WithLabels("new");

    private NetUserId _slowestUser;

    /// <summary>How many of a chunk's entities a session at this distance gets, the nearest to the root first.</summary>
    private int GetSentCount(PvsChunk chunk, float distance)
    {
        // Get the number of entities to send (i.e., basic LOD restrictions)
        // We add chunk-size here so that its consistent with the normal PVS range setting.
        // I.e., distance here is the Chebyshev distance to the centre of each chunk, but the normal pvs range only
        // required that the chunk be touching the box, not the centre.
        return distance <= (_viewSize + ChunkSize) / 2
            ? chunk.Contents.Count
            : chunk.LodCounts[0];
    }

    /// <summary>Runs on the session's thread, after its state is built and before its chunks are cleared.</summary>
    private void SampleView(PvsSession session)
    {
        var tick = _gameTiming.CurTick;
        var previous = session.SampledChunks;
        switch (tick.Value % ViewSampleInterval)
        {
            case ViewSampleInterval - 1:
                previous.Clear();
                session.SampledTick = tick;
                foreach (var (chunk, distance) in session.Chunks)
                {
                    previous[chunk] = GetSentCount(chunk, distance);
                }

                return;

            case 0 when session.SampledTick == tick - 1 && session.FromTick != GameTick.Zero:
                break;

            default:
                return;
        }

        int kept = 0, rebuilt = 0, entered = 0;
        int unchanged = 0, changed = 0, onRebuilt = 0, onEntered = 0;
        foreach (var (chunk, distance) in session.Chunks)
        {
            var count = GetSentCount(chunk, distance);
            if (!previous.TryGetValue(chunk, out var before))
            {
                entered++;
                onEntered += count;
            }
            else if (chunk.Populated == tick)
            {
                rebuilt++;
                onRebuilt += count;
            }
            else if (before != count)
            {
                entered++;
                onEntered += count;
            }
            else
            {
                kept++;
                var modified = CountModified(chunk, count, session.FromTick);
                changed += modified;
                unchanged += count - modified;
            }
        }

        previous.Clear();
        KeptChunks.Inc(kept);
        RebuiltChunks.Inc(rebuilt);
        EnteredChunks.Inc(entered);
        UnchangedViewEntities.Inc(unchanged);
        ChangedViewEntities.Inc(changed);
        RebuiltViewEntities.Inc(onRebuilt);
        EnteredViewEntities.Inc(onEntered);
    }

    private int CountModified(PvsChunk chunk, int count, GameTick fromTick)
    {
        var modified = 0;
        foreach (ref var ent in CollectionsMarshal.AsSpan(chunk.Contents)[..count])
        {
            if (_metadataMemory.GetRef(ent.Ptr.Index).LastModifiedTick > fromTick)
                modified++;
        }

        return modified;
    }

    /// <summary>Counts what the slowest session's state held, once every session is done.</summary>
    private void RecordSlowestSession(PvsSession session)
    {
        // Its state may have failed before it was built.
        var built = session.Built;
        if (!_sessionMetrics || built.Tick != _gameTiming.CurTick)
            return;

        SlowestBuild.Inc(Stopwatch.GetElapsedTime(0, built.BuildTime).TotalSeconds);
        SlowestSerialize.Inc(Stopwatch.GetElapsedTime(0, built.SerializeTime).TotalSeconds);
        SlowestInView.Inc(built.InView);
        SlowestStates.Inc(built.States);
        SlowestEntering.Inc(built.Entering);
        SlowestNew.Inc(built.New);

        if (built.Full)
            SlowestFull.Inc();

        if (session.Session.UserId == _slowestUser)
            SlowestRepeated.Inc();

        _slowestUser = session.Session.UserId;
    }

    /// <summary>For tests: chunks counted for a kind so far.</summary>
    internal static double ChunkViewsCounted(string kind) => ChunkViews.WithLabels(kind).Value;

    /// <summary>For tests: entities on chunks in view counted for a kind so far.</summary>
    internal static double ChunkViewEntitiesCounted(string kind) => ChunkViewEntities.WithLabels(kind).Value;

    /// <summary>For tests: seconds the slowest sessions spent on a phase so far.</summary>
    internal static double SlowestSecondsRecorded(string phase) => SlowestPhaseSeconds.WithLabels(phase).Value;

    /// <summary>For tests: entities handled for the slowest sessions so far.</summary>
    internal static double SlowestEntitiesCounted(string kind) => SlowestEntities.WithLabels(kind).Value;
}
