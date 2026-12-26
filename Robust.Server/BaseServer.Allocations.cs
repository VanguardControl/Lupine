using System;
using Prometheus;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;

namespace Robust.Server;

// Lupine: how much each part of the tick allocates. A long GC pause comes once the allocation budget is used up, so the
// largest allocators are the ones to fix. One tick in metrics.allocation_sample_interval is measured. Dividing a counter
// by robust_allocation_sampled_ticks_total gives bytes per tick.
//
// robust_server_allocated_bytes_total{area} counts the game thread only: "Network" is part of "Inputs", and the systems
// in robust_entity_systems_allocated_bytes_total are part of "Entities". "Process" is every thread for that whole tick,
// so what it holds beyond the rest was allocated by workers; robust_pvs_session_allocated_bytes_total has PVS's share.
internal sealed partial class BaseServer
{
    [Dependency] private IEntitySystemManager _entitySystemManager = default!;

    private static readonly Counter AllocatedBytes = Metrics.CreateCounter(
        "robust_server_allocated_bytes_total",
        "Bytes allocated during sampled ticks, by part of the tick",
        new CounterConfiguration { LabelNames = new[] { "area" } });

    private static readonly Counter AllocationSampledTicks = Metrics.CreateCounter(
        "robust_allocation_sampled_ticks_total",
        "Ticks whose allocations were counted");

    /// <summary>For tests: bytes counted for a part of the tick so far.</summary>
    internal static double AreaBytesAllocated(string area) => AllocatedBytes.WithLabels(area).Value;

    private bool _sampleAllocations;
    private long _processAllocated;

    /// <summary>Closes the tick that was sampled, if it was, and decides about the next one.</summary>
    private void UpdateAllocationSampling()
    {
        if (_sampleAllocations)
        {
            AllocatedBytes.WithLabels("Process").Inc(GC.GetTotalAllocatedBytes() - _processAllocated);
            AllocationSampledTicks.Inc();
        }

        // Decided here and not at the start of the tick, so that the packets handled before it count as well.
        var interval = _config.GetCVar(CVars.MetricsAllocationSampleInterval);
        _sampleAllocations = _entitySystemManager.MetricsEnabled
                             && interval > 0
                             && (_time.CurTick.Value + 1) % (uint) interval == 0;

        if (_entitySystemManager is EntitySystemManager systems)
            systems.SampleAllocations = _sampleAllocations;

        if (_sampleAllocations)
            _processAllocated = GC.GetTotalAllocatedBytes();
    }

    private AllocationCounter CountAllocations(string area)
    {
        return _sampleAllocations ? new AllocationCounter(AllocatedBytes.WithLabels(area)) : default;
    }

    /// <summary>Counts what the current thread allocates until it is disposed. The default value does nothing.</summary>
    private readonly struct AllocationCounter(Counter.Child counter) : IDisposable
    {
        private readonly Counter.Child? _counter = counter;
        private readonly long _start = GC.GetAllocatedBytesForCurrentThread();

        public void Dispose()
        {
            _counter?.Inc(GC.GetAllocatedBytesForCurrentThread() - _start);
        }
    }
}