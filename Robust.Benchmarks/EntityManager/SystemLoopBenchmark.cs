using System;
using System.Reflection;
using BenchmarkDotNet.Attributes;
using Prometheus;
using Robust.Shared.Analyzers;
using Robust.Shared.GameObjects;
using Robust.UnitTesting.Server;

namespace Robust.Benchmarks.EntityManager;

/// <summary>
/// The cost of the entity system loop itself, with as many systems as a live server has and none of them doing anything.
/// </summary>
[Virtual]
public class SystemLoopBenchmark
{
    private const int Systems = 1286;

    private EntitySystemManager _systems = default!;

    [Params(true)]
    public bool Metrics;

    [GlobalSetup]
    public void GlobalSetup()
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        _systems = (EntitySystemManager) sim.Resolve<IEntitySystemManager>();
        _systems.MetricsEnabled = Metrics;

        // Repeats a few empty systems in place of the real ones, each with a histogram of its own.
        var field = typeof(EntitySystemManager).GetField("_updateOrder", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var regType = field.FieldType.GetElementType()!;
        var order = Array.CreateInstance(regType, Systems);
        EntitySystem[] empty = [new EmptyA(), new EmptyB(), new EmptyC(), new EmptyD(), new EmptyE(), new EmptyF(), new EmptyG(), new EmptyH()];
        var histogram = Prometheus.Metrics.CreateHistogram("robust_benchmark_system_loop", "", new HistogramConfiguration
        {
            LabelNames = ["system"],
            Buckets = Histogram.ExponentialBuckets(0.000_001, 1.5, 25),
        });
        var counter = Prometheus.Metrics.CreateCounter("robust_benchmark_system_loop_bytes", "", new CounterConfiguration { LabelNames = ["system"] });

        for (var i = 0; i < Systems; i++)
        {
            var reg = Activator.CreateInstance(regType)!;
            foreach (var part in regType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                object? value = null;
                if (part.FieldType.IsInstanceOfType(empty[i % 8]))
                    value = empty[i % 8];
                else if (part.FieldType == typeof(string))
                    value = $"System{i}";
                else if (part.FieldType == typeof(Histogram.Child))
                    value = histogram.WithLabels($"System{i}");
                else if (part.FieldType == typeof(Counter.Child))
                    value = counter.WithLabels($"System{i}");

                part.SetValue(reg, value);
            }

            order.SetValue(reg, i);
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

    private abstract class Empty : EntitySystem
    {
        protected int Count;
    }

    private sealed class EmptyA : Empty { public override void Update(float frameTime) => Count++; }
    private sealed class EmptyB : Empty { public override void Update(float frameTime) => Count++; }
    private sealed class EmptyC : Empty { public override void Update(float frameTime) => Count++; }
    private sealed class EmptyD : Empty { public override void Update(float frameTime) => Count++; }
    private sealed class EmptyE : Empty { public override void Update(float frameTime) => Count++; }
    private sealed class EmptyF : Empty { public override void Update(float frameTime) => Count++; }
    private sealed class EmptyG : Empty { public override void Update(float frameTime) => Count++; }
    private sealed class EmptyH : Empty { public override void Update(float frameTime) => Count++; }
}