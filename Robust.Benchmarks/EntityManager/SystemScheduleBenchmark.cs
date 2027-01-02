using System;
using System.Reflection;
using BenchmarkDotNet.Attributes;
using Prometheus;
using Robust.Shared.Analyzers;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.UnitTesting.Server;

namespace Robust.Benchmarks.EntityManager;

/// <summary>
/// Lupine: what giving systems an interval saves. 400 of 1,286 systems walk 100 entities each and find no timer due, as
/// most systems of a live server do on most ticks. The others do nothing.
/// </summary>
[Virtual]
public partial class SystemScheduleBenchmark
{
    private const int Systems = 1286;
    private const int Walking = 400;
    private const int Entities = 100;

    private EntitySystemManager _systems = default!;

    /// <summary>The ticks from one update of a walking system to the next. 0 is for a system without an interval.</summary>
    [Params(0, 1, 4)]
    public uint Interval;

    [GlobalSetup]
    public void GlobalSetup()
    {
        var sim = RobustServerSimulation
            .NewSimulation()
            .RegisterComponents(factory => factory.RegisterClass<Timed>())
            .InitializeInstance();

        var entMan = sim.Resolve<IEntityManager>();
        for (var i = 0; i < Entities; i++)
        {
            entMan.AddComponent<Timed>(entMan.SpawnEntity(null, MapCoordinates.Nullspace));
        }

        _systems = (EntitySystemManager) sim.Resolve<IEntitySystemManager>();
        _systems.MetricsEnabled = true;

        // Repeats two systems in place of the real ones, each with metrics of its own.
        var field = typeof(EntitySystemManager).GetField("_updateOrder", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var regType = field.FieldType.GetElementType()!;
        var order = Array.CreateInstance(regType, Systems);
        var walking = new Walker(entMan);
        var idle = new Idle();
        var histogram = Metrics.CreateHistogram("robust_benchmark_system_schedule", "", new HistogramConfiguration
        {
            LabelNames = ["system"],
            Buckets = Histogram.ExponentialBuckets(0.000_001, 1.5, 25),
        });
        var counter = Metrics.CreateCounter("robust_benchmark_system_schedule_bytes", "", new CounterConfiguration { LabelNames = ["system"] });

        var turn = 0u;
        for (var i = 0; i < Systems; i++)
        {
            var walks = i * Walking / Systems != (i + 1) * Walking / Systems;
            EntitySystem system = walks ? walking : idle;
            var reg = Activator.CreateInstance(regType)!;
            Set("System", system);
            Set("EntitySystem", system);
            Set("ProfileName", $"System{i}");
            Set("Monitor", histogram.WithLabels($"System{i}"));
            Set("Allocated", counter.WithLabels($"System{i}"));
            if (walks && Interval != 0)
            {
                Set("Every", Interval);
                Set("Turn", turn++ % Interval);
            }

            order.SetValue(reg, i);
            continue;

            void Set(string name, object value)
            {
                regType.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(reg, value);
            }
        }

        field.SetValue(_systems, order);
    }

    [Benchmark(OperationsPerInvoke = 100)]
    public void Tick()
    {
        for (var i = 0; i < 100; i++)
        {
            _systems.TickUpdate(1f / 30f, noPredictions: false);
        }
    }

    [ComponentProtoName("SystemScheduleTimed")]
    public sealed partial class Timed : Component
    {
        public TimeSpan Next = TimeSpan.MaxValue;
    }

    private sealed class Walker(IEntityManager entMan) : EntitySystem
    {
        public int Due;

        public override void Update(float frameTime)
        {
            var now = TimeSpan.FromSeconds(1);
            var query = entMan.EntityQueryEnumerator<Timed>();
            while (query.MoveNext(out _, out var timed))
            {
                if (now >= timed.Next)
                    Due++;
            }
        }
    }

    private sealed class Idle : EntitySystem
    {
        public int Count;

        public override void Update(float frameTime) => Count++;
    }
}
