using System.Runtime.CompilerServices;

namespace Layeron.Plugin.Experimental;

/// <summary>
/// Extension points as two shapes: a point created implicitly by its contract's publisher, and a
/// capability slot that holds exactly one implementation. Both are meant to be used without an
/// explicit <c>DefinePoint</c> call and without reading a collection.
/// </summary>
internal static class ExtensionPointScenarios
{
    /// <summary>
    /// A reloadable publisher creates its point by contributing to it, and a dependent consumer of
    /// the same kind uses it without ever owning it. The point is rebuilt with the contract, and a
    /// dependent is always torn down before the point it contributes to can disappear.
    /// </summary>
    public static void ImplicitPointOwnership()
    {
        EnsureSamplePluginsExist(SamplePaths.MetricsHubPlugin, SamplePaths.MetricsReaderPlugin);
        Check.True(
            File.Exists(SamplePaths.Shared(SamplePaths.MetricsApi)),
            "the metrics contract was not deployed to plugins.shared.");

        const string pointId = "experimental.sample.metrics";

        var host = new ScenarioHost();
        using var manager = new PluginManager(host);

        Check.NotNull(manager.AddAssembly(SamplePaths.MetricsHubPlugin), "the metrics hub has no metadata.");
        Check.NotNull(manager.AddAssembly(SamplePaths.MetricsReaderPlugin), "the metrics reader has no metadata.");

        var report = manager.LoadAll();
        Check.True(report.Success, Describe(report));

        // Neither plugin calls DefinePoint. The hub publishes the contract, so its own contribution
        // creates the point; the reader contributes to the point it finds.
        var before = PointProbe.Read(manager, pointId);
        Check.True(before.Exists, "the publisher's first contribution must create the point implicitly.");
        Check.Equal("sample.metrics", before.Owner, "the point must belong to the contract's publisher.");
        Check.Equal(ExtensionPointCardinality.Many, before.Cardinality, "the default shape is a collection.");
        Check.Equal(2, before.Count, "the hub and the dependent reader must both contribute.");

        // The consumer cannot create or remove the point: its contribution is withdrawn with it, and
        // the publisher rebuilds the point together with the contract.
        Check.True(manager.Reload("sample.metrics"), "the publisher must reload.");
        Check.True(manager.IsLoaded("sample.metrics.reader"), "the dependent consumer must come back with it.");

        var afterReload = PointProbe.Read(manager, pointId);
        Check.True(afterReload.Exists, "the reloaded publisher must recreate the point.");
        Check.Equal("sample.metrics", afterReload.Owner, "ownership must survive the reload.");
        Check.Equal(2, afterReload.Count, "both plugins must contribute again.");

        // Point lifetime equals contract lifetime: unloading the publisher removes the point itself.
        Check.True(manager.Unload("sample.metrics"), "the publisher must unload.");
        Check.False(manager.IsLoaded("sample.metrics.reader"), "the consumer must cascade with the publisher.");
        Check.True(
            manager.GetPoint(pointId) is null,
            "the point must disappear with its publisher instead of lingering as an empty slot.");

        manager.Shutdown();
        Check.Equal(0, manager.VerifyUnloaded().Count, "the implicit point must not pin the contract context.");

        // The dependency edge is not a convention: a plugin that references the contract without
        // depending on its publisher is rejected before it can contribute. That is the structural
        // reason a contribution can never outlive the point it was added to.
        EnsureSamplePluginsExist(SamplePaths.RogueMetricsPlugin);

        using var rogue = new PluginManager(new ScenarioHost());
        Check.NotNull(rogue.AddAssembly(SamplePaths.MetricsHubPlugin), "the metrics hub has no metadata.");
        Check.NotNull(rogue.AddAssembly(SamplePaths.RogueMetricsPlugin), "the rogue plugin has no metadata.");

        var rogueReport = rogue.LoadAll();
        Check.False(rogueReport.Success, "the rogue plugin must not load.");
        Check.True(
            rogueReport.Failed.Any(failure =>
                failure.PluginId == "sample.metrics.rogue" &&
                failure.Reason.Contains("does not depend on 'sample.metrics'", StringComparison.Ordinal)),
            "the missing dependency must be the reported reason.");
        Check.False(rogue.IsLoaded("sample.metrics.rogue"), "a rejected contributor must never be active.");
    }

    /// <summary>
    /// A capability slot: exactly one live provider, rejected at registration time when a second one
    /// appears, and read as a value instead of a collection.
    /// </summary>
    public static void SingleSlotServices()
    {
        var host = new ScenarioHost();
        using (var manager = new PluginManager(host))
        {
            // The contract is host-carried, so only the host may declare the point.
            var point = manager.Points.DefinePoint<IHostClock>(
                displayName: "Host clock",
                cardinality: ExtensionPointCardinality.Single);

            manager.Add(InProcess("clock.a", context => new ClockProviderPlugin(context, "A", single: true)));
            manager.Add(InProcess(
                "clock.b",
                context => new ClockProviderPlugin(context, "B", single: true),
                dependencies: [new PluginDependency("clock.a")]));
            manager.Add(InProcess(
                "clock.reader",
                context => new ClockReaderPlugin(context, host),
                dependencies: [new PluginDependency("clock.a")]));

            var report = manager.LoadAll();

            Check.True(manager.IsLoaded("clock.a"), "the first provider must activate.");
            Check.False(manager.IsLoaded("clock.b"), "a second provider must be rejected.");
            Check.True(
                report.Failed.Any(failure =>
                    failure.PluginId == "clock.b" &&
                    failure.Reason.Contains("accepts a single contribution", StringComparison.Ordinal)),
                "the second provider must fail at registration, not be resolved by picking one.");
            Check.Equal(1, point.Count, "the slot must still hold exactly one contribution.");
            Check.Equal("A", point.GetSingle()?.Name, "the surviving provider must be the first one.");

            Check.True(
                host.PluginEvents.Contains("clock.reader:clock:A:A"),
                "a consumer must read the single value without touching the collection.");

            Check.Equal("A", manager.Points.Require<IHostClock>().Name, "the host must read the same value.");

            // Removing the provider empties the slot; no stale instance survives.
            Check.True(manager.Unload("clock.a"), "the provider must unload.");
            Check.False(manager.IsLoaded("clock.reader"), "depending on the provider must cascade.");
            Check.Equal(0, point.Count, "the slot must be empty after the provider is gone.");
            Check.True(point.GetSingle() is null, "an empty slot must read as null, not as the old value.");
            Check.True(manager.Points.TryGet<IHostClock>() is null, "the host must observe the empty slot.");
            Check.True(
                Throws(() => manager.Points.Require<IHostClock>(), "no contribution"),
                "Require must fail loudly when the slot is empty.");
        }

        // The collection shape and the slot shape are not interchangeable.
        var collectionHost = new ScenarioHost();
        using (var manager = new PluginManager(collectionHost))
        {
            manager.Points.DefinePoint<IHostClock>(displayName: "Host clocks");
            manager.Add(InProcess("clock.provide", context => new ClockProviderPlugin(context, "P", single: true)));

            var report = manager.LoadAll();
            Check.True(
                report.Failed.Any(failure =>
                    failure.PluginId == "clock.provide" &&
                    failure.Reason.Contains("cannot be used as a single slot", StringComparison.Ordinal)),
                "Provide must refuse a point that is defined as a collection.");
        }

        // Only the publisher may create a point implicitly.
        var rogueHost = new ScenarioHost();
        using (var manager = new PluginManager(rogueHost))
        {
            manager.Add(InProcess("clock.rogue", context => new RogueClockPlugin(context)));

            var report = manager.LoadAll();
            Check.True(
                report.Failed.Any(failure =>
                    failure.PluginId == "clock.rogue" &&
                    failure.Reason.Contains("cannot create it implicitly", StringComparison.Ordinal)),
                "a non-publisher must not create a point by contributing to it.");
        }
    }

    /// <summary>
    /// The GUI foundation, with no UI framework involved: a plugin creates its own view object inside
    /// its load context, the host reads it, and unloading the plugin withdraws the contribution and
    /// releases the object. Registration promises only that the object is provided - creating,
    /// showing and closing it stays the host's business.
    /// </summary>
    public static void PluginCreatedViews()
    {
        EnsureSamplePluginsExist(
            SamplePaths.ApplicationPlugin,
            SamplePaths.FeaturePlugin,
            SamplePaths.TopPlugin,
            SamplePaths.SharedContract);

        const string pointId = "experimental.sample.views";

        var host = new ScenarioHost();
        using var manager = new PluginManager(host);

        Check.NotNull(manager.AddAssembly(SamplePaths.ApplicationPlugin), "the app plugin has no metadata.");
        Check.NotNull(manager.AddAssembly(SamplePaths.FeaturePlugin), "the feature plugin has no metadata.");
        Check.NotNull(manager.AddAssembly(SamplePaths.TopPlugin), "the top plugin has no metadata.");

        var report = manager.LoadAll();
        Check.True(report.Success, Describe(report));

        Check.True(
            host.PluginEvents.Contains("sample.app:view-added:sample.feature:Feature window"),
            "the host must see the view a plugin brings.");

        var point = manager.GetPoint(pointId);
        Check.NotNull(point, "the application plugin must publish the view point.");
        Check.Equal(1, point!.Count, "exactly one plugin contributes a view.");

        // The object the plugin returns is created in the plugin's load context: that is what makes
        // "the plugin brings its own window" work without the host referencing any UI or plugin type.
        var created = ViewProbe.Read(point);
        Check.Equal("FeatureViewContent", created.Type, "the host must receive the plugin's own object.");
        Check.Equal(
            "Layeron.Plugin.Experimental.Sample.Feature",
            created.Assembly,
            "the view object must come from the plugin's load context.");

        Check.True(manager.Unload("sample.feature"), "the feature plugin must unload.");
        Check.True(
            host.PluginEvents.Contains("sample.app:view-removed:sample.feature"),
            "removal must be observable before the plugin is gone.");

        var after = manager.GetPoint(pointId);
        Check.NotNull(after, "the view point belongs to the application root and must survive.");
        Check.Equal(0, after!.Count, "the plugin's view must be withdrawn together with the plugin.");
        Check.True(after.SingleItem is null, "the host must not keep the withdrawn view.");

        manager.Shutdown();
        Check.Equal(0, manager.VerifyUnloaded().Count, "the host must not retain the plugin's view object.");
    }

    private static PluginDescriptor InProcess(
        string id,
        Func<IPluginContext, IPlugin> factory,
        IReadOnlyList<PluginDependency>? dependencies = null) =>
        new()
        {
            Id = id,
            Name = id,
            Version = "1.0.0",
            ApiVersion = PluginApi.Version,
            Dependencies = dependencies ?? [],
            Factory = factory
        };

    private static bool Throws(Action action, string expectedFragment)
    {
        try
        {
            action();
            return false;
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message.Contains(expectedFragment, StringComparison.Ordinal);
        }
    }

    private static string Describe(LoadReport report) =>
        report.Success
            ? "load succeeded."
            : "load failed: " + string.Join(
                "; ",
                report.Failed.Select(failure => $"{failure.PluginId}: {failure.Reason}"));

    private static void EnsureSamplePluginsExist(params string[] paths)
    {
        foreach (var path in paths)
        {
            if (!File.Exists(path))
            {
                throw new InvalidOperationException(
                    $"Sample plugin not built: '{path}'. Build the solution (or this project) first.");
            }
        }
    }
}

/// <summary>
/// Reads a plugin-created view through reflection and returns only strings.
/// <para>
/// This mirrors <see cref="PointProbe"/>: the scenario must not keep the view object, its type or its
/// assembly alive, otherwise the leak check would be measuring the test rather than the host. The
/// method is non-inlined so the caller's frame does not retain anything either.
/// </para>
/// </summary>
internal static class ViewProbe
{
    public readonly record struct Snapshot(string Type, string Assembly);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static Snapshot Read(IExtensionPoint point)
    {
        var view = point.Items.Single();
        var create = view.GetType().GetMethod("CreateView")
            ?? throw new InvalidOperationException("The contributed view has no CreateView method.");

        var created = create.Invoke(view, null)
            ?? throw new InvalidOperationException("The contributed view returned null.");

        return new Snapshot(created.GetType().Name, created.GetType().Assembly.GetName().Name ?? "");
    }
}
