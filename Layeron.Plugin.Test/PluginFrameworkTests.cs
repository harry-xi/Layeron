using Microsoft.VisualStudio.TestTools.UnitTesting;
using Layeron.Plugin;

namespace Layeron.Plugin.Test;

internal sealed class TestLog : IPluginLog
{
    public List<string> Infos { get; } = [];

    public List<string> Warnings { get; } = [];

    public List<string> Errors { get; } = [];

    public void Debug(string message)
    {
    }

    public void Info(string message) => Infos.Add(message);

    public void Warn(string message) => Warnings.Add(message);

    public void Error(string message, Exception? exception = null) => Errors.Add(message);
}

internal sealed class HostClock(string name) : IHostClock
{
    public string Name { get; } = name;
}

public interface IHostClock
{
    string Name { get; }
}

public interface IOptionalCapability
{
}

internal static class TestDescriptors
{
    public static PluginDescriptor InProcess(
        string id,
        Func<IPluginContext, IPlugin>? factory = null,
        string version = "1.0.0",
        PluginLifetime lifetime = PluginLifetime.Reloadable,
        IReadOnlyList<PluginDependency>? dependencies = null) => new()
        {
            Id = id,
            Name = id,
            Version = version,
            ApiVersion = PluginApi.Version,
            Lifetime = lifetime,
            Dependencies = dependencies ?? [],
            Factory = factory ?? (context => new RecordingPlugin(context))
        };

    private sealed class RecordingPlugin(IPluginContext context) : IPlugin
    {
        public void Activate() => context.Log.Info($"{context.PluginId}:Activate");
    }
}

[TestClass]
public sealed class DependencyAndLifecycleTests
{
    [TestMethod]
    public void Loads_dependencies_first_in_deterministic_order()
    {
        using var manager = new PluginManager(new TestLog());
        var order = new List<string>();

        manager.Add(TestDescriptors.InProcess(
            "b",
            context => new OrderPlugin(context, order),
            dependencies: [new PluginDependency("a")]));
        manager.Add(TestDescriptors.InProcess("a", context => new OrderPlugin(context, order)));
        manager.Add(TestDescriptors.InProcess("c", context => new OrderPlugin(context, order)));

        var report = manager.LoadAll();

        Assert.IsTrue(report.Success, Describe(report));
        CollectionAssert.AreEqual(new[] { "a", "b", "c" }, order);
    }

    [TestMethod]
    public void Missing_dependency_fails_without_activating_dependent()
    {
        using var manager = new PluginManager(new TestLog());
        manager.Add(TestDescriptors.InProcess(
            "consumer",
            dependencies: [new PluginDependency("missing")]));

        var report = manager.LoadAll();

        Assert.IsFalse(report.Success);
        Assert.IsFalse(manager.IsLoaded("consumer"));
        Assert.IsTrue(report.Failed.Any(f => f.PluginId == "consumer" && f.Reason.Contains("missing")));
    }

    [TestMethod]
    public void Dependency_cycle_fails_all_members()
    {
        using var manager = new PluginManager(new TestLog());
        manager.Add(TestDescriptors.InProcess("a", dependencies: [new PluginDependency("b")]));
        manager.Add(TestDescriptors.InProcess("b", dependencies: [new PluginDependency("a")]));

        var report = manager.LoadAll();

        Assert.IsTrue(report.Failed.Any(f => f.PluginId == "a" && f.Reason.Contains("cycle")));
        Assert.IsTrue(report.Failed.Any(f => f.PluginId == "b" && f.Reason.Contains("cycle")));
        Assert.IsFalse(manager.IsLoaded("a"));
        Assert.IsFalse(manager.IsLoaded("b"));
    }

    [TestMethod]
    public void Optional_dependency_is_absent_or_a_real_edge()
    {
        using var manager = new PluginManager(new TestLog());
        var probe = "";
        manager.Add(TestDescriptors.InProcess(
            "consumer",
            context =>
            {
                probe = context.GetDependency("provider") is null ? "absent" : "present";
                return new NoopPlugin();
            },
            dependencies: [new PluginDependency("provider", Optional: true)]));

        Assert.IsTrue(manager.LoadAll().Success);
        Assert.AreEqual("absent", probe);

        manager.Add(TestDescriptors.InProcess("provider"));
        Assert.IsTrue(manager.LoadAll().Success);
        Assert.AreEqual(1, manager.Plugins.Count(p => p.Id == "consumer"));
        Assert.AreEqual("absent", probe);

        Assert.IsTrue(manager.Reload("consumer"));
        Assert.AreEqual("present", probe);
        Assert.IsTrue(manager.Unload("provider"));
        Assert.IsFalse(manager.IsLoaded("consumer"));
    }

    [TestMethod]
    public void Reload_replaces_instance_and_disposes_old_scope()
    {
        using var manager = new PluginManager(new TestLog());
        var created = 0;
        var disposed = 0;

        manager.Add(TestDescriptors.InProcess("reloadable", context =>
        {
            var number = ++created;
            context.Registry.Track(new ActionDisposable(() => disposed++));
            return new NoopPlugin();
        }));

        Assert.IsTrue(manager.LoadAll().Success);
        Assert.AreEqual(1, created);
        Assert.AreEqual(0, disposed);

        Assert.IsTrue(manager.Reload("reloadable"));
        Assert.AreEqual(2, created);
        Assert.AreEqual(1, disposed);
        Assert.AreEqual(0, manager.VerifyUnloaded().Count);

        Assert.IsTrue(manager.Unload("reloadable"));
        Assert.AreEqual(2, disposed);
        Assert.IsFalse(manager.IsLoaded("reloadable"));
    }

    [TestMethod]
    public void Unload_cascades_dependents_in_reverse_order()
    {
        using var manager = new PluginManager(new TestLog());
        var events = new List<string>();

        manager.Add(TestDescriptors.InProcess("base", context =>
        {
            context.Registry.Track(new ActionDisposable(() => events.Add("dispose:base")));
            return new NoopPlugin();
        }));
        manager.Add(TestDescriptors.InProcess(
            "dependent",
            context =>
            {
                context.Registry.Track(new ActionDisposable(() => events.Add("dispose:dependent")));
                return new NoopPlugin();
            },
            dependencies: [new PluginDependency("base")]));
        manager.Add(TestDescriptors.InProcess(
            "top",
            context =>
            {
                context.Registry.Track(new ActionDisposable(() => events.Add("dispose:top")));
                return new NoopPlugin();
            },
            dependencies: [new PluginDependency("dependent")]));

        Assert.IsTrue(manager.LoadAll().Success);
        Assert.IsTrue(manager.Unload("base"));

        CollectionAssert.AreEqual(
            new[] { "dispose:top", "dispose:dependent", "dispose:base" },
            events);
        Assert.IsFalse(manager.IsLoaded("base"));
        Assert.IsFalse(manager.IsLoaded("dependent"));
        Assert.IsFalse(manager.IsLoaded("top"));
    }

    [TestMethod]
    public void Application_plugin_cannot_be_unloaded_or_reloaded()
    {
        using var manager = new PluginManager(new TestLog());
        manager.Add(TestDescriptors.InProcess(
            "app",
            context => new ApplicationProbe(),
            lifetime: PluginLifetime.Application));

        Assert.IsTrue(manager.LoadAll().Success);
        Assert.IsFalse(manager.Unload("app"));
        Assert.IsFalse(manager.Reload("app"));
        Assert.IsTrue(manager.IsLoaded("app"));
    }

    [TestMethod]
    public void Constructor_failure_rolls_back_context_and_reports_real_exception()
    {
        using var manager = new PluginManager(new TestLog());
        var disposed = 0;

        manager.Add(TestDescriptors.InProcess("bad", context =>
            throw new InvalidOperationException("constructor failure")));
        manager.Add(TestDescriptors.InProcess("tracked", context =>
        {
            context.Registry.Track(new ActionDisposable(() => disposed++));
            throw new InvalidOperationException("tracked failure");
        }));

        var report = manager.LoadAll();

        Assert.IsFalse(report.Success);
        Assert.AreEqual(1, disposed);
        Assert.IsTrue(report.Failed.Any(f =>
            f.PluginId == "tracked" && f.Reason.Contains("tracked failure")));
        Assert.IsTrue(report.Failed.Any(f =>
            f.PluginId == "bad" && f.Reason.Contains("constructor failure")));
    }

    private static string Describe(LoadReport report) =>
        string.Join("; ", report.Failed.Select(f => $"{f.PluginId}: {f.Reason}"));

    private sealed class NoopPlugin : IPlugin
    {
        public void Activate()
        {
        }
    }

    private sealed class OrderPlugin(IPluginContext context, List<string> order) : IPlugin
    {
        public void Activate() => order.Add(context.PluginId);
    }

    private sealed class ApplicationProbe : IApplicationPlugin
    {
        public void OnLoad()
        {
        }

        public void Activate()
        {
        }

        public void OnEnable()
        {
        }

        public void OnHostShutdown()
        {
        }
    }
}

[TestClass]
public sealed class SingleSlotContractTests
{
    [TestMethod]
    public void Host_root_contract_is_read_through_require_and_tryget()
    {
        using var manager = new PluginManager(new TestLog());
        var clock = new HostClock("host-clock");
        manager.DefineRootContract<IHostClock>(clock, displayName: "Host clock");

        string? required = null;
        string? optional = null;
        IOptionalCapability? missing = null;

        manager.Add(TestDescriptors.InProcess("reader", context =>
        {
            required = context.Registry.Require<IHostClock>().Name;
            optional = context.Registry.TryGet<IHostClock>()?.Name;
            missing = context.Registry.TryGet<IOptionalCapability>();
            return new NoopPlugin();
        }));

        var report = manager.LoadAll();

        Assert.IsTrue(report.Success, Describe(report));
        Assert.AreEqual("host-clock", required);
        Assert.AreEqual("host-clock", optional);
        Assert.IsNull(missing);
        Assert.AreSame(clock, manager.Points.Require<IHostClock>());
    }

    [TestMethod]
    public void Second_provider_is_rejected_at_activation()
    {
        using var manager = new PluginManager(new TestLog());
        manager.DefineRootContract<IHostClock>(new HostClock("host"));

        manager.Add(TestDescriptors.InProcess("provider", context =>
        {
            context.Registry.Provide<IHostClock>(new HostClock("plugin"));
            return new NoopPlugin();
        }));

        var report = manager.LoadAll();

        Assert.IsFalse(manager.IsLoaded("provider"));
        Assert.IsTrue(report.Failed.Any(f =>
            f.PluginId == "provider" && f.Reason.Contains("single contribution")));
        Assert.AreEqual("host", manager.Points.Require<IHostClock>().Name);
    }

    [TestMethod]
    public void Plugin_slot_clears_when_provider_unloads()
    {
        using var manager = new PluginManager(new TestLog());
        manager.Points.DefinePoint<IHostClock>(displayName: "plugin clock", cardinality: ExtensionPointCardinality.Single);

        manager.Add(TestDescriptors.InProcess("provider", context =>
        {
            context.Registry.Provide<IHostClock>(new HostClock("provider"));
            return new NoopPlugin();
        }));
        manager.Add(TestDescriptors.InProcess(
            "reader",
            context =>
            {
                Assert.AreEqual("provider", context.Registry.Require<IHostClock>().Name);
                return new NoopPlugin();
            },
            dependencies: [new PluginDependency("provider")]));

        Assert.IsTrue(manager.LoadAll().Success);
        Assert.IsTrue(manager.Unload("provider"));
        Assert.IsNull(manager.Points.TryGet<IHostClock>());
        Assert.Throws<InvalidOperationException>(() => manager.Points.Require<IHostClock>());
    }

    [TestMethod]
    public void Provide_refuses_collection_point_and_requires_definition()
    {
        using var manager = new PluginManager(new TestLog());
        manager.Points.DefinePoint<IHostClock>(displayName: "many");
        Assert.Throws<InvalidOperationException>(
            () => manager.Points.Provide(new HostClock("x")));

        using var other = new PluginManager(new TestLog());
        Assert.Throws<InvalidOperationException>(
            () => other.Points.Provide(new HostClock("x")));
    }

    private static string Describe(LoadReport report) =>
        string.Join("; ", report.Failed.Select(f => $"{f.PluginId}: {f.Reason}"));

    private sealed class NoopPlugin : IPlugin
    {
        public void Activate()
        {
        }
    }
}

[TestClass]
public sealed class ContractOwnershipTests
{
    [TestMethod]
    public void Published_contract_is_shared_by_dependent_consumer()
    {
        var plugins = Path.Combine(AppContext.BaseDirectory, "plugins");
        var shared = Path.Combine(AppContext.BaseDirectory, "plugins.shared");
        Assert.IsTrue(File.Exists(Path.Combine(shared, "Layeron.Plugin.Test.Fixtures.Contracts.dll")),
            "The fixture contract was not deployed to plugins.shared.");

        using var manager = new PluginManager(
            new TestLog(),
            new PluginManagerOptions { SharedPluginDirectory = shared });
        Assert.IsNotNull(manager.AddAssembly(Path.Combine(plugins, "Layeron.Plugin.Test.Fixtures.App.dll")));
        Assert.IsNotNull(manager.AddAssembly(Path.Combine(plugins, "Layeron.Plugin.Test.Fixtures.Consumer.dll")));

        var report = manager.LoadAll();

        Assert.IsTrue(report.Success, Describe(report));
        Assert.IsTrue(manager.ContractRootsFrozen);
        CollectionAssert.Contains(manager.ContractRoots.ToList(), "test.app");
        var point = manager.GetPoint("layeron.test.observers");
        Assert.IsNotNull(point);
        Assert.AreEqual("test.app", point!.OwnerPluginId);
        Assert.AreEqual(2, point.Count);

        Assert.IsTrue(manager.Unload("test.consumer"));
        Assert.AreEqual(1, manager.GetPoint("layeron.test.observers")!.Count);
        Assert.AreEqual(0, manager.VerifyUnloaded().Count);
    }

    [TestMethod]
    public void Contract_consumer_without_publisher_dependency_is_rejected()
    {
        var plugins = Path.Combine(AppContext.BaseDirectory, "plugins");
        var shared = Path.Combine(AppContext.BaseDirectory, "plugins.shared");

        using var manager = new PluginManager(
            new TestLog(),
            new PluginManagerOptions { SharedPluginDirectory = shared });
        Assert.IsNotNull(manager.AddAssembly(Path.Combine(plugins, "Layeron.Plugin.Test.Fixtures.App.dll")));
        Assert.IsNotNull(manager.AddAssembly(Path.Combine(plugins, "Layeron.Plugin.Test.Fixtures.Rogue.dll")));

        var report = manager.LoadAll();

        Assert.IsFalse(manager.IsLoaded("test.rogue"));
        Assert.IsTrue(report.Failed.Any(f =>
            f.PluginId == "test.rogue" &&
            f.Reason.Contains("does not depend on 'test.app'")));
    }

    private static string Describe(LoadReport report) =>
        string.Join("; ", report.Failed.Select(f => $"{f.PluginId}: {f.Reason}"));
}

[TestClass]
public sealed class ConcurrencyTests
{
    [TestMethod]
    public void Concurrent_activation_of_same_candidate_creates_one_instance()
    {
        using var manager = new PluginManager(new TestLog());
        var created = 0;
        var activated = 0;
        var start = new ManualResetEventSlim(false);

        manager.Add(TestDescriptors.InProcess(
            "same",
            context =>
            {
                Interlocked.Increment(ref created);
                return new SlowCountingPlugin(() => Interlocked.Increment(ref activated));
            }));

        var tasks = new[]
        {
            Task.Run(() =>
            {
                start.Wait();
                return manager.LoadAll();
            }),
            Task.Run(() =>
            {
                start.Wait();
                return manager.LoadAll();
            })
        };

        start.Set();
        var reports = Task.WhenAll(tasks).GetAwaiter().GetResult();

        Assert.AreEqual(1, created);
        Assert.AreEqual(1, activated);
        Assert.IsTrue(manager.IsLoaded("same"));
        Assert.AreEqual(1, manager.Plugins.Count(plugin => plugin.Id == "same"));
        Assert.AreEqual(1, reports.Sum(report => report.Loaded.Count(id => id == "same")));
    }

    [TestMethod]
    public void Concurrent_activation_of_fixture_app_registers_root_contract_once()
    {
        var plugins = Path.Combine(AppContext.BaseDirectory, "plugins");
        var shared = Path.Combine(AppContext.BaseDirectory, "plugins.shared");
        Assert.IsTrue(File.Exists(Path.Combine(shared, "Layeron.Plugin.Test.Fixtures.Contracts.dll")),
            "The fixture contract was not deployed to plugins.shared.");

        using var manager = new PluginManager(
            new TestLog(),
            new PluginManagerOptions { SharedPluginDirectory = shared });
        Assert.IsNotNull(manager.AddAssembly(Path.Combine(plugins, "Layeron.Plugin.Test.Fixtures.App.dll")));

        var start = new ManualResetEventSlim(false);
        var tasks = new[]
        {
            Task.Run(() =>
            {
                start.Wait();
                return manager.LoadAll();
            }),
            Task.Run(() =>
            {
                start.Wait();
                return manager.LoadAll();
            })
        };

        start.Set();
        var reports = Task.WhenAll(tasks).GetAwaiter().GetResult();

        Assert.IsTrue(manager.IsLoaded("test.app"));
        Assert.AreEqual(1, manager.Plugins.Count(plugin => plugin.Id == "test.app"));
        Assert.AreEqual(1, manager.ContractContexts.Count(context =>
            context.OwnerPluginId == "test.app" && context.IsRoot));
        Assert.AreEqual(1, reports.Sum(report => report.Loaded.Count(id => id == "test.app")));

        var point = manager.GetPoint("layeron.test.observers");
        Assert.IsNotNull(point);
        Assert.AreEqual("test.app", point!.OwnerPluginId);
        Assert.AreEqual(1, point.Count);
    }

    [TestMethod]
    public void Concurrent_activation_of_different_candidates_activates_each_once()
    {
        using var manager = new PluginManager(new TestLog());
        var aActivated = 0;
        var bActivated = 0;

        manager.Add(TestDescriptors.InProcess(
            "a",
            context => new SlowCountingPlugin(() => Interlocked.Increment(ref aActivated))));
        manager.Add(TestDescriptors.InProcess(
            "b",
            context => new SlowCountingPlugin(() => Interlocked.Increment(ref bActivated))));

        var start = new ManualResetEventSlim(false);
        var tasks = new[]
        {
            Task.Run(() =>
            {
                start.Wait();
                return manager.LoadAll();
            }),
            Task.Run(() =>
            {
                start.Wait();
                return manager.LoadAll();
            })
        };

        start.Set();
        _ = Task.WhenAll(tasks).GetAwaiter().GetResult();

        Assert.AreEqual(1, aActivated);
        Assert.AreEqual(1, bActivated);
        Assert.IsTrue(manager.IsLoaded("a"));
        Assert.IsTrue(manager.IsLoaded("b"));
        Assert.AreEqual(2, manager.Plugins.Count);
    }

    [TestMethod]
    public void Shutdown_during_activation_rejects_the_activation()
    {
        using var manager = new PluginManager(new TestLog());
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);

        manager.Add(TestDescriptors.InProcess("blocked", context =>
        {
            entered.Set();
            release.Wait();
            return new NoopPlugin();
        }));

        var load = Task.Run(() => manager.LoadAll());

        try
        {
            Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(10)), "Activation did not start.");
            manager.Shutdown();
        }
        finally
        {
            release.Set();
        }

        var report = load.GetAwaiter().GetResult();

        Assert.IsFalse(manager.IsLoaded("blocked"));
        Assert.IsTrue(report.Failed.Any(failure =>
            failure.PluginId == "blocked" && failure.Reason.Contains("shut down")));
    }

    private sealed class SlowCountingPlugin(Action onActivate) : IPlugin
    {
        public void Activate()
        {
            Thread.Sleep(50);
            onActivate();
        }
    }

    private sealed class NoopPlugin : IPlugin
    {
        public void Activate()
        {
        }
    }
}
