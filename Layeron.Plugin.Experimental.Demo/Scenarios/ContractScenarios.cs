namespace Layeron.Plugin.Experimental;

/// <summary>
/// Contract groups and optional dependencies: the two behaviours that make hot reload well defined
/// once a contract belongs to the plugin that publishes it.
/// </summary>
internal static class ContractScenarios
{
    /// <summary>
    /// Two plugins that share a contract published by one of them form a single contract group, and
    /// an absent optional dependency is a valid state the plugin can observe.
    /// </summary>
    public static void ContractTreeAndOptionalDependency()
    {
        EnsureSamplePluginsExist(SamplePaths.MetricsHubPlugin, SamplePaths.MetricsReaderPlugin);
        Check.True(
            File.Exists(SamplePaths.Shared(SamplePaths.MetricsApi)),
            "the metrics contract was not deployed to plugins.shared.");

        using var directory = new TemporaryDirectory(SamplePaths.SharedContractDirectory);
        var host = new ScenarioHost();
        using var manager = new PluginManager(
            host,
            new PluginManagerOptions { SharedPluginDirectory = directory.Path });

        Check.NotNull(manager.AddAssembly(SamplePaths.MetricsHubPlugin), "the metrics hub has no metadata.");
        Check.NotNull(manager.AddAssembly(SamplePaths.MetricsReaderPlugin), "the metrics reader has no metadata.");

        var report = manager.LoadAll();
        Check.True(report.Success, Describe(report));

        // The structure follows the dependency graph: the publisher owns one context, the consumer
        // owns none - it resolves the contract through its ancestor instead of joining a group.
        var context = manager.ContractContexts.Single();
        Check.Equal("sample.metrics", context.OwnerPluginId, "only the publisher may own a contract context.");
        Check.Sequence(context.Contracts, SamplePaths.MetricsApi);
        Check.False(context.IsRoot, "a reloadable publisher must not own a root context.");

        var point = PointProbe.Read(manager, "experimental.sample.metrics");
        Check.True(point.Exists, "the hub must publish the metrics point.");
        Check.Equal(2, point.Count, "the hub and the reader must both contribute to the shared point.");
        Check.True(
            point.Location is not null &&
            point.Location.StartsWith(directory.Path, StringComparison.OrdinalIgnoreCase),
            "the contract must be loaded from the configured shared directory.");

        Check.True(
            host.PluginEvents.Any(item =>
                item.StartsWith("sample.metrics.reader:Activate", StringComparison.Ordinal) &&
                item.Contains("optional.sample.optional=absent", StringComparison.Ordinal)),
            "an absent optional dependency must be observable and must not block activation.");

        // The optional dependency is not loaded, so the probe answers null but still names it.
        Check.NotNull(
            manager.Describe("sample.metrics.reader"),
            "the reader itself must be describable.");

        manager.Shutdown();
        Check.Equal(0, manager.ContractContexts.Count,
            "shutdown must release every live contract context.");
    }

    /// <summary>
    /// A contract update is a plugin hot update: a new deployment of the group's contracts becomes
    /// visible, the group is rebuilt, and every consumer binds to the new type identity.
    /// </summary>
    public static void ContractHotUpdate()
    {
        EnsureSamplePluginsExist(SamplePaths.MetricsHubPlugin, SamplePaths.MetricsReaderPlugin);

        using var deployed = new TemporaryDirectory(SamplePaths.SharedContractDirectory);
        using var redeployed = new TemporaryDirectory(SamplePaths.SharedContractDirectory);
        var host = new ScenarioHost();
        using var manager = new PluginManager(
            host,
            new PluginManagerOptions { SharedPluginDirectory = deployed.Path });

        Check.NotNull(manager.AddAssembly(SamplePaths.MetricsHubPlugin), "the metrics hub has no metadata.");
        Check.NotNull(manager.AddAssembly(SamplePaths.MetricsReaderPlugin), "the metrics reader has no metadata.");
        Check.True(manager.LoadAll().Success, "the metrics group must load.");

        var before = PointProbe.Read(manager, "experimental.sample.metrics");
        Check.True(before.Exists, "the metrics point is missing before the update.");

        var readerActivations = Check.CountStartingWith(host.PluginEvents, "sample.metrics.reader:Activate");

        // A new deployment of the same contract, still binary compatible. The host never overwrites
        // a mapped assembly in place: the deployment directory is switched, which is also how a
        // versioned distribution works.
        Check.True(
            ContractFile.PatchModuleVersion(redeployed.Path, SamplePaths.MetricsApi),
            "could not redeploy the metrics contract with a new identity.");

        manager.Options.SharedPluginDirectory = redeployed.Path;

        var update = manager.ReloadChangedContracts();
        Check.True(update.Changed, "the changed contract was not detected.");
        Check.True(update.ChangedContracts.Contains(SamplePaths.MetricsApi), "the changed contract must be named.");
        Check.Equal(0, update.RootContractsChanged.Count, "no root contract may be involved in an updatable change.");
        Check.True(update.Failures.Count == 0, Describe(update.Failures));
        Check.Sequence(update.ReloadedPlugins, "sample.metrics");

        Check.True(manager.IsLoaded("sample.metrics"), "the publisher must come back.");
        Check.True(manager.IsLoaded("sample.metrics.reader"), "the consumer must be reloaded with its group.");
        Check.Equal(
            readerActivations + 1,
            Check.CountStartingWith(host.PluginEvents, "sample.metrics.reader:Activate"),
            "the consumer must be re-activated, not left on the old contract identity.");

        var after = PointProbe.Read(manager, "experimental.sample.metrics");
        Check.True(after.Exists, "the point must be republished by the rebuilt group.");
        Check.Equal(2, after.Count, "the reloaded hub and consumer must contribute again.");
        Check.Equal(before.TypeName, after.TypeName,
            "the contract's type name must be stable across the update.");
        Check.False(
            string.Equals(before.Mvid, after.Mvid, StringComparison.OrdinalIgnoreCase),
            "the rebuilt group must load the redeployed contract, not the old bytes.");
        Check.False(
            string.Equals(before.Location, after.Location, StringComparison.OrdinalIgnoreCase),
            "the rebuilt group must read the contract from the new deployment.");

        var leaked = manager.VerifyUnloaded();
        Check.Equal(0, leaked.Count, $"leaked load contexts after a contract update: {string.Join(", ", leaked)}");
    }

    /// <summary>
    /// The root of the contract tree is immutable: application-lifetime plugins and the host itself
    /// are sealed after the application phase, so a reloadable subtree can be rebuilt underneath it
    /// without any root contract identity changing.
    /// </summary>
    public static void ContractRootsAreFrozen()
    {
        EnsureSamplePluginsExist(SamplePaths.ApplicationPlugin, SamplePaths.FeaturePlugin);

        using var deployed = new TemporaryDirectory(SamplePaths.SharedContractDirectory);
        using var redeployed = new TemporaryDirectory(SamplePaths.SharedContractDirectory);
        var host = new ScenarioHost();
        using var manager = new PluginManager(
            host,
            new PluginManagerOptions { SharedPluginDirectory = deployed.Path });

        Check.False(manager.ContractRootsFrozen, "the root must stay open until the application phase ends.");

        Check.NotNull(manager.AddAssembly(SamplePaths.ApplicationPlugin), "the app plugin has no metadata.");
        Check.NotNull(manager.AddAssembly(SamplePaths.FeaturePlugin), "the feature plugin has no metadata.");
        Check.True(manager.LoadAll().Success, "the rooted sample chain must load.");

        Check.True(manager.ContractRootsFrozen, "the root must be frozen once the application phase ends.");
        Check.Sequence(manager.ContractRoots, "host", "sample.app");

        // sample.feature has no contract of its own; it resolves through the root.
        var root = manager.ContractContexts.Single();
        Check.Equal("sample.app", root.OwnerPluginId, "only the root publisher owns a contract context.");
        Check.True(root.IsRoot, "an application publisher must own a root context.");

        var before = PointProbe.Read(manager, "experimental.sample.observers");
        Check.True(before.Exists, "the root must publish the observer point.");

        var featureActivations = Check.Count(host.PluginEvents, "sample.feature:Activate");
        Check.True(manager.Reload("sample.feature"), "a reloadable plugin below the root must reload.");
        Check.Equal(
            featureActivations + 1,
            Check.Count(host.PluginEvents, "sample.feature:Activate"),
            "the reloadable subtree must come back.");

        // The root survives the subtree reload untouched: same plugin, same context, same type.
        Check.True(manager.IsLoaded("sample.app"), "the root plugin must survive a subtree reload.");
        var after = PointProbe.Read(manager, "experimental.sample.observers");
        Check.Equal(before.Mvid, after.Mvid, "a root contract must not be reloaded by a subtree reload.");
        Check.Equal(before.Location, after.Location, "a root contract must keep its deployment.");
        Check.Equal(1, manager.ContractContexts.Count, "the root must still own exactly one context.");

        // A root contract can never be replaced while the host lives. The deployed file stays mapped
        // by the non-collectible root context, so the upgrade is a new deployment, not an in-place
        // overwrite - exactly the same story as a real versioned distribution.
        Check.True(
            ContractFile.PatchModuleVersion(redeployed.Path, Path.GetFileNameWithoutExtension(SamplePaths.SharedContract)),
            "could not redeploy the root contract.");

        manager.Options.SharedPluginDirectory = redeployed.Path;

        var update = manager.ReloadChangedContracts();
        Check.Equal(0, update.ReloadedPlugins.Count, "the root must never be reloaded.");
        Check.Equal(
            1,
            update.RootContractsChanged.Count,
            "a root contract change must be reported as belonging to the root.");
        Check.True(
            update.RootContractsChanged.Contains(SamplePaths.ActionsApi, StringComparer.OrdinalIgnoreCase),
            "the changed root contract must be named.");
        Check.True(update.Success, "a root contract change is a diagnostic, not a failure.");

        // The root context is still the original one.
        Check.Equal(1, manager.ContractContexts.Count, "the root must still own exactly one context.");
        var still = PointProbe.Read(manager, "experimental.sample.observers");
        Check.Equal(before.Mvid, still.Mvid, "the root contract must not have been re-read.");
    }

    /// <summary>
    /// Optional dependencies: absent is valid, present is a real edge, and a later installation does
    /// not silently re-activate the already running consumer.
    /// </summary>
    public static void OptionalDependencies()
    {
        // A missing required dependency still fails even when an optional one is also declared.
        var strictHost = new ScenarioHost();
        using (var strictManager = new PluginManager(strictHost))
        {
            strictManager.Add(InProcess(
                "strict",
                dependencies:
                [
                    new PluginDependency("provider", Optional: true),
                    new PluginDependency("missing.required")
                ]));

            var strict = strictManager.LoadAll();
            Check.True(
                strict.Failed.Any(failure =>
                    failure.PluginId == "strict" &&
                    failure.Reason.Contains("missing.required", StringComparison.Ordinal)),
                "a missing required dependency must still fail the load.");
        }

        var host = new ScenarioHost();
        using var manager = new PluginManager(host);

        manager.Add(InProcess("consumer", dependencies: [new PluginDependency("provider", Optional: true)]));
        Check.True(manager.LoadAll().Success, "an absent optional dependency must not block activation.");
        Check.True(manager.IsLoaded("consumer"), "the consumer must be active without its optional dependency.");
        Check.True(manager.Describe("provider") is null, "the optional dependency must not be loaded.");

        manager.Add(InProcess("provider"));
        var providerAdded = manager.LoadAll();
        Check.True(providerAdded.Success, Describe(providerAdded));
        Check.True(manager.IsLoaded("provider"), "the optional provider should load on its own.");
        Check.Equal(1, Check.Count(host.PluginEvents, "consumer:Activate"),
            "installing a provider must not re-activate an already running consumer.");

        // Explicitly reloading the consumer re-resolves the now-present dependency.
        Check.True(manager.Reload("consumer"), "the consumer should reload.");
        Check.Equal(2, Check.Count(host.PluginEvents, "consumer:Activate"),
            "reloading the consumer must create a fresh activation.");

        // Once present, an optional dependency is a real edge: unloading it cascades.
        Check.True(manager.Unload("provider"), "the provider should unload.");
        Check.False(manager.IsLoaded("consumer"), "a present optional dependency must cascade on unload.");

        // A present provider that is too old is still a failure, exactly like a required dependency.
        manager.Add(InProcess("provider", version: "1.0.0"));
        manager.Add(InProcess(
            "strict.consumer",
            dependencies: [new PluginDependency("provider", "2.0.0", Optional: true)]));
        var versioned = manager.LoadAll();
        Check.True(
            versioned.Failed.Any(failure =>
                failure.PluginId == "strict.consumer" &&
                failure.Reason.Contains("below the required", StringComparison.Ordinal)),
            "a present optional dependency must still honour its minimum version.");
    }

    private static PluginDescriptor InProcess(
        string id,
        string version = "1.0.0",
        PluginLifetime lifetime = PluginLifetime.Reloadable,
        IReadOnlyList<PluginDependency>? dependencies = null) =>
        new()
        {
            Id = id,
            Name = id,
            Version = version,
            ApiVersion = PluginApi.Version,
            Lifetime = lifetime,
            Dependencies = dependencies ?? [],
            Factory = context => new RecordingPlugin(context, id)
        };

    private sealed class RecordingPlugin(IPluginContext context, string id) : IPlugin
    {
        public void Activate() =>
            context.Services.Log.Info($"{id}:Activate");
    }

    private static string Describe(LoadReport report) =>
        report.Success
            ? "load succeeded."
            : "load failed: " + string.Join(
                "; ",
                report.Failed.Select(failure => $"{failure.PluginId}: {failure.Reason}"));

    private static string Describe(IReadOnlyList<PluginFailure> failures) =>
        failures.Count == 0
            ? "no failures."
            : "failures: " + string.Join("; ", failures.Select(failure => $"{failure.PluginId}: {failure.Reason}"));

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

    /// <summary>A copy of the deployed contract directory that a scenario may mutate.</summary>
    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory(string source)
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"layeron-contracts-{Guid.NewGuid():N}");

            Directory.CreateDirectory(Path);

            foreach (var file in Directory.EnumerateFiles(source, "*.dll", SearchOption.TopDirectoryOnly))
                File.Copy(file, System.IO.Path.Combine(Path, System.IO.Path.GetFileName(file)));
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A load context may still hold a file handle; the temp folder is disposable anyway.
            }
        }
    }
}

/// <summary>
/// Reads an extension point through the non-generic view and returns only strings.
/// <para>
/// This is deliberate: the scenario must not keep a <c>Type</c> or <c>IExtensionPoint</c> from a
/// collectible contract context alive, otherwise the leak check would be measuring the test itself.
/// </para>
/// </summary>
internal static class PointProbe
{
    public readonly record struct Snapshot(
        bool Exists,
        int Count,
        string? TypeName,
        string? Mvid,
        string? Location,
        string? Owner,
        ExtensionPointCardinality Cardinality);

    public static Snapshot Read(PluginManager manager, string pointId)
    {
        var point = manager.GetPoint(pointId);
        if (point is null)
            return new Snapshot(false, 0, null, null, null, null, default);

        var type = point.ContributionType;
        var assembly = type.Assembly;

        return new Snapshot(
            true,
            point.Count,
            type.FullName,
            assembly.ManifestModule.ModuleVersionId.ToString("N"),
            assembly.Location,
            point.OwnerPluginId,
            point.Cardinality);
    }
}

/// <summary>
/// Test-side contract deployment helper: rewrites only the module version id of a deployed assembly,
/// which is exactly what the host treats as "this contract changed" while keeping the API binary
/// compatible.
/// </summary>
internal static class ContractFile
{
    public static bool PatchModuleVersion(string directory, string assemblyName)
    {
        var path = Path.Combine(directory, $"{assemblyName}.dll");
        if (!File.Exists(path))
            return false;

        var current = ContractFileInfo.TryReadModuleVersion(path);
        if (current is null)
            return false;

        var original = Guid.ParseExact(current, "N").ToByteArray();
        var bytes = File.ReadAllBytes(path);

        var offset = IndexOf(bytes, original);
        if (offset < 0)
            return false;

        // Keep it a valid GUID that cannot collide with the current one.
        var replacement = Guid.NewGuid().ToByteArray();
        Buffer.BlockCopy(replacement, 0, bytes, offset, replacement.Length);
        File.WriteAllBytes(path, bytes);

        return true;
    }

    private static int IndexOf(byte[] haystack, byte[] needle)
    {
        for (var i = 0; i <= haystack.Length - needle.Length; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j])
                {
                    match = false;
                    break;
                }
            }

            if (match)
                return i;
        }

        return -1;
    }
}
