using Moq;
using NUnit.Framework;
using Robust.Server.Configuration;
using Robust.Shared.Configuration;
using Robust.Shared.ContentPack;
using Robust.Shared.Exceptions;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Log;
using Robust.Shared.Network;
using Robust.Shared.Profiling;
using Robust.Shared.Reflection;
using Robust.Shared.Replays;
using Robust.Shared.Timing;
using Serilog.Events;

namespace Robust.UnitTesting.Shared.GameObjects;

/// <summary>
/// Lupine: systems with an interval update once in that many ticks, take turns doing so and get all the time that went by.
/// </summary>
[TestFixture]
[TestOf(typeof(EntitySystemManager))]
internal sealed class EntitySystemManagerScheduleTest
{
    /// <summary>Seconds in a tick. Sums of it are exact, so lost time can't pass for rounding.</summary>
    private const float Tick = 1 / 32f;

    private static readonly Type[] Listed = { typeof(SystemA), typeof(SystemB), typeof(SystemC), typeof(SystemD) };
    private static readonly Type[] All = Listed.Append(typeof(SystemE)).ToArray();

    private EntitySystemManager _systems = default!;
    private Journal _journal = default!;

    [TearDown]
    public void TearDown()
    {
        IoCManager.Clear();
    }

    [Test]
    public void SystemsWithTheSameIntervalTakeTurns()
    {
        Start(All);
        SetIntervals(4);
        _systems.ScheduleEnabled = true;

        // All of them update right after a change. In the next four ticks each gets its turn.
        Run(1);
        Assert.That(_journal.Updates, Has.Count.EqualTo(All.Length));
        Run(4);
        _journal.Updates.Clear();

        Run(40);
        var ticks = _journal.Updates.GroupBy(update => update.Tick).ToArray();
        Assert.That(ticks, Has.Length.EqualTo(40));
        foreach (var tick in ticks)
        {
            Assert.That(tick.Count(), Is.EqualTo(2), "one of the four and the one without an interval");
            Assert.That(tick.Single(update => update.System != typeof(SystemE)).Time, Is.EqualTo(4 * Tick));
            Assert.That(tick.Single(update => update.System == typeof(SystemE)).Time, Is.EqualTo(Tick));
        }

        foreach (var system in Listed)
        {
            Assert.That(_journal.Updates.Count(update => update.System == system), Is.EqualTo(10), system.Name);
        }
    }

    [Test]
    public void ChangesLoseNoTimeAndKeepTheOrder()
    {
        Start(All);
        var order = _systems.TickUpdateOrder.ToArray();
        var random = new Random(1);
        for (var i = 0; i < 500; i++)
        {
            if (random.Next(6) == 0)
                _systems.SetInterval(Listed[random.Next(Listed.Length)], random.Next(1, 9));

            if (random.Next(20) == 0)
                _systems.ScheduleEnabled = !_systems.ScheduleEnabled;

            Run(1);
        }

        // Off, whatever a system is still owed comes with the next tick.
        _systems.ScheduleEnabled = false;
        Run(1);

        foreach (var system in All)
        {
            var last = 0;
            foreach (var update in _journal.Updates.Where(update => update.System == system))
            {
                Assert.That(update.Tick - last, Is.InRange(1, 8), system.Name);
                Assert.That(update.Time, Is.EqualTo((update.Tick - last) * Tick), system.Name);
                last = update.Tick;
            }

            Assert.That(last, Is.EqualTo(501), system.Name);
        }

        foreach (var tick in _journal.Updates.GroupBy(update => update.Tick))
        {
            Assert.That(tick.Select(update => Array.IndexOf(order, update.System)), Is.Ordered);
        }
    }

    [Test]
    public void SwitchedOffEverySystemUpdatesEveryTick()
    {
        Start(All);
        SetIntervals(4);

        // A tick of this length is not exact, and has to arrive as it is.
        Run(10, 0.1f);
        Assert.That(_journal.Updates, Has.Count.EqualTo(10 * All.Length));
        Assert.That(_journal.Updates.Select(update => update.Time), Is.All.EqualTo(0.1f));
    }

    [Test]
    public void IntervalCanBeSetWhileSystemsInitialize()
    {
        Start(typeof(SystemA), typeof(SettingSystem));
        Assert.That(_systems.GetInterval(typeof(SystemA)), Is.EqualTo(4));
        Assert.That(_systems.GetInterval(typeof(SettingSystem)), Is.EqualTo(1));

        _systems.ScheduleEnabled = true;
        Run(5);
        _journal.Updates.Clear();
        Run(20);
        Assert.That(_journal.Updates.Count(update => update.System == typeof(SystemA)), Is.EqualTo(5));
        Assert.That(_journal.Updates.Count(update => update.System == typeof(SettingSystem)), Is.EqualTo(20));
    }

    [Test]
    public void MistakesAreReported()
    {
        Start(All);
        var log = new LogCatcher();
        IoCManager.Resolve<ILogManager>().RootSawmill.AddHandler(log);

        Assert.Throws<ArgumentOutOfRangeException>(() => _systems.SetInterval(typeof(SystemA), 0));
        _systems.SetInterval(typeof(SystemA), 2);
        Assert.That(Errors(), Is.Empty);

        // Nothing of exactly this type updates, only systems that derive from it.
        _systems.SetInterval(typeof(TestSystem), 2);
        Assert.That(Errors(), Has.Length.EqualTo(1));
        Assert.That(Errors()[0], Does.Contain(nameof(TestSystem)));
        return;

        string[] Errors() => log.CaughtLogs
            .Where(message => message.Level >= LogEventLevel.Error)
            .Select(message => message.RenderMessage())
            .ToArray();
    }

    private void SetIntervals(int ticks)
    {
        foreach (var system in Listed)
        {
            _systems.SetInterval(system, ticks);
        }
    }

    private void Run(int ticks, float frameTime = Tick)
    {
        for (var i = 0; i < ticks; i++)
        {
            _journal.Tick++;
            _systems.TickUpdate(frameTime, noPredictions: false);
        }
    }

    /// <summary>Starts a system manager that has only these systems.</summary>
    private void Start(params Type[] systems)
    {
        var deps = new DependencyCollection();
        deps.Register<IRuntimeLog, RuntimeLog>();
        deps.Register<ILogManager, LogManager>();
        deps.Register<IGameTiming, GameTiming>();
        deps.RegisterInstance<INetManager>(new Mock<INetManager>().Object);
        deps.Register<IConfigurationManager, ServerNetConfigurationManager>();
        deps.Register<IServerNetConfigurationManager, ServerNetConfigurationManager>();
        deps.Register<ProfManager, ProfManager>();
        deps.Register<IDynamicTypeFactory, DynamicTypeFactory>();
        deps.Register<IDynamicTypeFactoryInternal, DynamicTypeFactory>();
        deps.RegisterInstance<IModLoader>(new Mock<IModLoader>().Object);
        deps.Register<IEntitySystemManager, EntitySystemManager>();
        deps.RegisterInstance<IReplayRecordingManager>(new Mock<IReplayRecordingManager>().Object);

        var reflection = new Mock<IReflectionManager>();
        reflection.Setup(p => p.GetAllChildren<IEntitySystem>(false)).Returns(systems);
        deps.RegisterInstance<IReflectionManager>(reflection.Object);

        var factory = new Mock<IComponentFactory>();
        factory.Setup(p => p.AllRegisteredTypes).Returns(Enumerable.Empty<Type>());
        deps.RegisterInstance<IComponentFactory>(factory.Object);

        var entities = new Mock<IEntityManager>();
        entities.Setup(p => p.ComponentFactory).Returns(factory.Object);
        deps.RegisterInstance<IEntityManager>(entities.Object);

        deps.BuildGraph();
        IoCManager.InitThread(deps, true);

        _systems = (EntitySystemManager) deps.Resolve<IEntitySystemManager>();
        _systems.Initialize();

        _journal = new Journal();
        foreach (var system in systems)
        {
            ((TestSystem) _systems.GetEntitySystem(system)).Journal = _journal;
        }
    }

    private sealed class Journal
    {
        public int Tick;
        public readonly List<(int Tick, Type System, float Time)> Updates = new();
    }

    [Reflect(false)]
    private abstract class TestSystem : IEntitySystem
    {
        public Journal Journal = default!;

        public virtual IEnumerable<Type> UpdatesAfter => Enumerable.Empty<Type>();
        public virtual IEnumerable<Type> UpdatesBefore => Enumerable.Empty<Type>();
        public bool UpdatesOutsidePrediction => true;
        public virtual void Initialize() { }
        public void Shutdown() { }
        public void Update(float frameTime) => Journal.Updates.Add((Journal.Tick, GetType(), frameTime));
        public void FrameUpdate(float frameTime) { }
    }

    [Reflect(false)]
    private sealed class SystemA : TestSystem;

    [Reflect(false)]
    private sealed class SystemB : TestSystem
    {
        public override IEnumerable<Type> UpdatesAfter => new[] { typeof(SystemC) };
    }

    [Reflect(false)]
    private sealed class SystemC : TestSystem
    {
        public override IEnumerable<Type> UpdatesBefore => new[] { typeof(SystemD) };
    }

    [Reflect(false)]
    private sealed class SystemD : TestSystem;

    /// <summary>Has no interval in any of the tests.</summary>
    [Reflect(false)]
    private sealed class SystemE : TestSystem;

    [Reflect(false)]
    private sealed class SettingSystem : TestSystem
    {
        public override void Initialize()
        {
            ((EntitySystemManager) IoCManager.Resolve<IEntitySystemManager>()).SetInterval(typeof(SystemA), 4);
        }
    }
}
