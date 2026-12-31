using System.Reflection;
using System.Runtime.Loader;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace Layeron.Plugin;

public sealed class PluginManagerOptions
{
    /// <summary>Reject descriptors whose declared API major version differs from the host's.</summary>
    public bool EnforceApiVersion { get; set; } = true;

    /// <summary>After an assembly-backed plugin is unloaded, try to collect its load context.</summary>
    public bool VerifyUnload { get; set; } = true;

    /// <summary>
    /// Folder holding plugin-published contract assemblies. Contracts are grouped, and each group is
    /// owned by one collectible load context, so a contract can be replaced by rebuilding its group.
    /// </summary>
    public string SharedPluginDirectory { get; set; } = Path.Combine(
        AppContext.BaseDirectory,
        "plugins.shared");
}

/// <summary>
/// Owns discovery results, the dependency graph, plugin activation, contract groups and the host
/// lifecycle.
/// <para>
/// Two invariants explain most of the behaviour:
/// </para>
/// <list type="number">
/// <item>A plugin is only ever activated after every present dependency is already loaded.
/// Ordering, cascade unload, reload and application shutdown all fall out of that.</item>
/// <item>A contract is owned by the plugin that publishes it, so a contract update is the same event
/// as a hot update of its publisher. Rebuilding a contract group therefore reloads the whole
/// dependency chain that shares the contract, rather than patching a type identity in place.</item>
/// </list>
/// </summary>
public sealed class PluginManager : IDisposable
{
    private readonly Dictionary<string, PluginDescriptor> _candidates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PluginRuntime> _active = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SourceRegistration> _sources = new(StringComparer.Ordinal);

    /// <summary>Live contract context per publishing plugin; a plugin that publishes nothing has none.</summary>
    private readonly Dictionary<string, RootContractContext> _rootContexts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PluginContractContext> _pluginContexts = new(StringComparer.Ordinal);

    private readonly Dictionary<string, IReadOnlyList<string>> _references = new(StringComparer.Ordinal);
    private readonly HashSet<string> _processedDescriptors = new(StringComparer.Ordinal);
    private readonly List<PendingUnload> _pendingUnload = [];
    private readonly Lock _gate = new();

    // Serializes a complete activation attempt (claim -> context -> instance -> Activate -> commit).
    // _gate only guards state snapshots and is never held across plugin code; activation is a
    // low-frequency UI operation, so a dedicated synchronous gate avoids exposing partial state while
    // still matching the manager's synchronous API surface.
    private readonly Lock _activationGate = new();
    private readonly ContractCatalog _contracts;

    private long _sequence;
    private bool _initialized;
    private bool _shutdown;
    private bool _contractRootsFrozen;
    private List<string> _contractRoots = [];
    private readonly List<IDisposable> _hostContributions = [];

    public PluginManager(IPluginLog log, PluginManagerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(log);
        Log = log;
        Options = options ?? new PluginManagerOptions();
        _contracts = new ContractCatalog(
            () => Options.SharedPluginDirectory,
            message => Log.Warn(message));
        _contracts.Refresh();

        // A point may only be created by the plugin that publishes its contract assembly, so the
        // registry needs the same ownership answer the contract tree uses.
        Points = new PointRegistry(PublisherOf);
    }

    /// <summary>Host-side diagnostic log exposed to plugins through <see cref="IPluginContext.Log"/>.</summary>
    public IPluginLog Log { get; }

    public PluginManagerOptions Options { get; }

    /// <summary>Extension points visible to every plugin.</summary>
    public PointRegistry Points { get; }

    /// <summary>Raised when the active plugin set changes.</summary>
    public event Action? Changed;

    /// <summary>
    /// Descriptors of the active plugins, in activation order. They are the same type used for
    /// discovery, completed by the manager so host-discovered plugins and a loader's children expose
    /// the same fields. <see cref="PluginDescriptor.SourceId"/> tells them apart.
    /// </summary>
    public IReadOnlyList<PluginDescriptor> Plugins
    {
        get
        {
            lock (_gate)
            {
                return
                [
                    .. _active.Values
                        .OrderBy(plugin => plugin.ActivationOrder)
                        .Select(plugin => plugin.Descriptor)
                ];
            }
        }
    }

    public IReadOnlyCollection<string> LoadedIds
    {
        get
        {
            lock (_gate)
            {
                return _active.Keys.ToHashSet(StringComparer.Ordinal);
            }
        }
    }

    public bool IsLoaded(string pluginId)
    {
        lock (_gate)
        {
            return _active.ContainsKey(pluginId);
        }
    }

    /// <summary>Simple names of the deployed contract assemblies.</summary>
    public IReadOnlyCollection<string> SharedContractNames => _contracts.Names;

    /// <summary>
    /// Every live contract context, split by kind. A root context belongs to an application-lifetime
    /// publisher and is fixed for the process; a plugin context belongs to a reloadable publisher and
    /// is replaced whenever that publisher's subtree is rebuilt.
    /// </summary>
    public IReadOnlyList<ContractContextInfo> ContractContexts
    {
        get
        {
            lock (_gate)
            {
                var roots = _rootContexts.Values
                    .OrderBy(context => context.OwnerPluginId, StringComparer.Ordinal)
                    .Select(context => new ContractContextInfo(
                        context.OwnerPluginId,
                        [.. context.Names.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)],
                        IsRoot: true));

                var plugins = _pluginContexts.Values
                    .OrderBy(context => context.OwnerPluginId, StringComparer.Ordinal)
                    .Select(context => new ContractContextInfo(
                        context.OwnerPluginId,
                        [.. context.Names.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)],
                        IsRoot: false));

                return [.. roots, .. plugins];
            }
        }
    }

    /// <summary>
    /// Application-lifetime plugins: the immutable root of the contract tree. Their contract contexts
    /// are non-collectible, so every reloadable subtree below them can be rebuilt while the root's
    /// type identities stay fixed.
    /// </summary>
    public IReadOnlyList<string> ContractRoots
    {
        get
        {
            lock (_gate)
            {
                return [.. _contractRoots];
            }
        }
    }

    /// <summary>
    /// True once the application-lifetime plugins have finished loading and the contract roots have
    /// been sealed. From then on the root set can never change - which is why an application plugin is
    /// not allowed to depend on a reloadable contract.
    /// </summary>
    public bool ContractRootsFrozen
    {
        get
        {
            lock (_gate)
            {
                return _contractRootsFrozen;
            }
        }
    }

    public ExtensionPoint<T>? GetPoint<T>(string? key = null) => Points.GetPoint<T>(key);

    /// <summary>Non-generic lookup for host code that must not reference a plugin contract.</summary>
    public IExtensionPoint? GetPoint(string id) => Points.GetPoint(id);

    /// <summary>
    /// Defines and provides a host-root contract in one step: the contract type must be host-carried,
    /// the point is created as a single-value slot and the value is registered as the host's
    /// contribution. The returned handle can be disposed to withdraw the value; the manager also
    /// withdraws it on shutdown.
    /// <para>
    /// Plugins obtain the value with <see cref="IPluginRegistry.Require{T}"/> /
    /// <see cref="IPluginRegistry.TryGet{T}"/>; there is no service-locator or aggregate-service API.
    /// </para>
    /// </summary>
    public IDisposable DefineRootContract<T>(
        T value,
        string? displayName = null,
        string? key = null) where T : class
    {
        ThrowIfShutdown();
        ArgumentNullException.ThrowIfNull(value);

        Points.DefinePoint<T>(key, displayName, ExtensionPointCardinality.Single);
        var handle = Points.Provide(value, key);
        lock (_gate)
        {
            _hostContributions.Add(handle);
        }

        return handle;
    }

    /// <summary>
    /// The plugin that publishes the contract assembly a type comes from, or
    /// <see cref="PluginDescriptor.HostSourceId"/> when the assembly is host-carried.
    /// <para>
    /// This is the answer the extension point registry uses to decide who may create a point: a
    /// point belongs to the same plugin the contract's type identity belongs to, so the point is
    /// rebuilt exactly when the contract is rebuilt. A type's own plugin assembly (a contract the
    /// plugin carries itself) is attributed to that plugin as well.
    /// </para>
    /// </summary>
    public string PublisherOf(Type contractType)
    {
        ArgumentNullException.ThrowIfNull(contractType);

        var assembly = contractType.Assembly;
        var name = assembly.GetName().Name;

        if (name is not null)
        {
            lock (_gate)
            {
                foreach (var (id, context) in _rootContexts)
                {
                    if (context.Names.Contains(name, StringComparer.OrdinalIgnoreCase))
                        return id;
                }

                foreach (var (id, context) in _pluginContexts)
                {
                    if (context.Names.Contains(name, StringComparer.OrdinalIgnoreCase))
                        return id;
                }
            }
        }

        return AssemblyLoadContext.GetLoadContext(assembly) is PluginLoadContext plugin
            ? plugin.OwnerPluginId
            : PluginDescriptor.HostSourceId;
    }

    /// <summary>
    /// Describes a plugin by id if it is loaded and, when <paramref name="requestedBy"/> is given,
    /// declares it as a dependency (required or optional). This is how a plugin probes an optional
    /// dependency without inventing a contract type for the probe itself.
    /// </summary>
    public PluginDescriptor? Describe(string pluginId, string? requestedBy = null)
    {
        lock (_gate)
        {
            if (!_active.TryGetValue(pluginId, out var runtime))
                return null;

            if (requestedBy is not null)
            {
                var declared = _active.TryGetValue(requestedBy, out var requester)
                    ? requester.Descriptor
                    : _candidates.GetValueOrDefault(requestedBy);

                if (declared is null ||
                    !declared.Dependencies.Any(dependency =>
                        string.Equals(dependency.Id, pluginId, StringComparison.Ordinal)))
                {
                    return null;
                }
            }

            return runtime.Descriptor;
        }
    }

    // -----------------------------------------------------------------------
    //  Discovery
    // -----------------------------------------------------------------------

    /// <summary>
    /// Adds a candidate. Nothing is activated until <see cref="LoadAll"/>; adding the whole
    /// discovery result first is what lets the resolver see the complete dependency graph.
    /// </summary>
    public bool Add(PluginDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.ApiVersion);
        ThrowIfShutdown();

        lock (_gate)
        {
            if (_active.ContainsKey(descriptor.Id) ||
                !_candidates.TryAdd(descriptor.Id, descriptor.WithDefaults(null)))
            {
                Log.Debug($"Plugin '{descriptor.Id}' is already loaded or pending; ignoring duplicate.");
                return false;
            }
        }

        return true;
    }

    /// <summary>Reads one assembly's metadata and adds it as a candidate.</summary>
    public PluginDescriptor? AddAssembly(string assemblyPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assemblyPath);
        ThrowIfShutdown();

        var metadata = PluginMetadataReader.TryRead(assemblyPath);
        if (metadata is null)
        {
            Log.Debug($"Skipping '{Path.GetFileName(assemblyPath)}': no plugin metadata.");
            return null;
        }

        if (string.IsNullOrWhiteSpace(metadata.ApiVersion))
        {
            Log.Warn(
                $"Skipping '{Path.GetFileName(assemblyPath)}': " +
                $"no {PluginMetadataKeys.ApiVersion} metadata.");
            return null;
        }

        if (!IsAssemblyApiCompatible(metadata.ApiVersion, assemblyPath))
            return null;

        var descriptor = new PluginDescriptor
        {
            Id = metadata.Id,
            Name = metadata.Name,
            Version = metadata.Version,
            Description = metadata.Description,
            ApiVersion = metadata.ApiVersion,
            Lifetime = metadata.Lifetime,
            Dependencies = metadata.Dependencies,
            Contracts = metadata.Contracts,
            AssemblyPath = assemblyPath
        };

        var references = AssemblyReferenceReader.TryRead(assemblyPath);
        var stored = descriptor.WithDefaults(null);

        lock (_gate)
        {
            if (_active.ContainsKey(stored.Id))
            {
                Log.Debug($"Plugin '{stored.Id}' is already loaded; ignoring duplicate.");
                return null;
            }

            if (!_candidates.TryAdd(stored.Id, stored))
            {
                Log.Debug($"Plugin '{stored.Id}' is already pending; ignoring duplicate.");
                return null;
            }

            // The descriptor and its reference table enter together, so a duplicate path can never
            // overwrite the references of the plugin that actually owns the id.
            _references[stored.Id] = references;
        }

        return stored;
    }

    /// <summary>Adds every assembly with plugin metadata from a directory, then loads everything.</summary>
    public LoadReport LoadDirectory(string directory)
    {
        ThrowIfShutdown();

        if (!Directory.Exists(directory))
            return new LoadReport([], []);

        foreach (var file in EnumeratePluginAssemblies(directory))
            AddAssembly(file);

        return LoadAll();
    }

    /// <summary>Adds one assembly and loads it immediately.</summary>
    public bool LoadAssembly(string assemblyPath) =>
        AddAssembly(assemblyPath) is not null && LoadAll().Success;

    // -----------------------------------------------------------------------
    //  Plugin sources (application plugins acting as loaders)
    // -----------------------------------------------------------------------

    /// <summary>Ids of the currently registered sources.</summary>
    public IReadOnlyCollection<string> SourceIds
    {
        get
        {
            lock (_gate)
            {
                return _sources.Keys.ToHashSet(StringComparer.Ordinal);
            }
        }
    }

    internal void RegisterSource(IPluginSource source, PluginContext owner)
    {
        ThrowIfShutdown();

        if (owner.Descriptor.Lifetime != PluginLifetime.Application)
        {
            throw new InvalidOperationException(
                "Only application-lifetime plugins may register a plugin source.");
        }

        if (string.IsNullOrWhiteSpace(source.Id))
            throw new InvalidOperationException("A plugin source must have an id.");

        // "host" is the pseudo-source every host-discovered descriptor reports. Allowing a real
        // source to take it would make source reload and host discovery indistinguishable.
        if (string.Equals(source.Id, PluginDescriptor.HostSourceId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Plugin source id '{PluginDescriptor.HostSourceId}' is reserved for host discovery.");
        }

        lock (_gate)
        {
            if (!_sources.TryAdd(source.Id, new SourceRegistration(source, owner)))
            {
                throw new InvalidOperationException(
                    $"Plugin source '{source.Id}' is already registered.");
            }
        }

        Log.Debug($"Registered plugin source '{source.Id}' owned by '{owner.PluginId}'.");
    }

    internal void RemoveSource(IPluginSource source)
    {
        List<PluginRuntime> doomed;

        lock (_gate)
        {
            if (!_sources.TryGetValue(source.Id, out var registration) ||
                !ReferenceEquals(registration.Source, source))
            {
                return;
            }

            _sources.Remove(source.Id);

            foreach (var id in _candidates
                         .Where(pair => pair.Value.SourceId == source.Id)
                         .Select(pair => pair.Key)
                         .ToList())
            {
                _candidates.Remove(id);
            }

            foreach (var key in _processedDescriptors
                         .Where(key => key.StartsWith($"{source.Id}::", StringComparison.Ordinal))
                         .ToList())
            {
                _processedDescriptors.Remove(key);
            }

            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var runtime in _active.Values.Where(plugin => plugin.Descriptor.SourceId == source.Id))
            {
                foreach (var dependent in DependentsClosure(runtime.Id))
                    ids.Add(dependent.Id);
            }

            doomed = [.. ids
                .Select(id => _active[id])
                .Where(plugin => plugin.Lifetime != PluginLifetime.Application)
                .OrderByDescending(plugin => plugin.ActivationOrder)];
        }

        // Disposing a source handle unregisters the source and must not leave its already active
        // children running without an owner. Their descriptors are gone from the candidate set, so
        // they only come back when a source is registered and reloads them again.
        UnloadPlugins(doomed, $"removal of source '{source.Id}'");
    }

    /// <summary>
    /// Unloads everything a source currently provides (plus any dependents outside the source),
    /// then discovers and loads it again. This is the loader's "rescan" operation.
    /// </summary>
    public LoadReport ReloadSource(string sourceId)
    {
        ThrowIfShutdown();
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);

        List<PluginRuntime> doomed;

        lock (_gate)
        {
            if (!_sources.ContainsKey(sourceId))
            {
                return new LoadReport(
                    [],
                    [new PluginFailure(sourceId, $"Plugin source '{sourceId}' is not registered.")]);
            }

            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var runtime in _active.Values.Where(plugin => plugin.Descriptor.SourceId == sourceId))
            {
                foreach (var dependent in DependentsClosure(runtime.Id))
                    ids.Add(dependent.Id);
            }

            doomed = [.. ids
                .Select(id => _active[id])
                .OrderByDescending(plugin => plugin.ActivationOrder)];

            if (doomed.FirstOrDefault(plugin => plugin.Lifetime == PluginLifetime.Application) is { } blocked)
            {
                return new LoadReport(
                    [],
                    [new PluginFailure(
                        sourceId,
                        $"Cannot reload source '{sourceId}': application-lifetime plugin '{blocked.Id}' " +
                        "is the target or depends on it.")]);
            }

            // A reload is a fresh discovery: pending candidates and processed markers from the
            // previous pass must not suppress the source's output.
            foreach (var id in _candidates
                         .Where(pair => pair.Value.SourceId == sourceId)
                         .Select(pair => pair.Key)
                         .ToList())
            {
                _candidates.Remove(id);
            }

            foreach (var key in _processedDescriptors
                         .Where(key => key.StartsWith($"{sourceId}::", StringComparison.Ordinal))
                         .ToList())
            {
                _processedDescriptors.Remove(key);
            }
        }

        UnloadPlugins(doomed, $"reload of source '{sourceId}'");

        var report = LoadAll();
        Log.Info(
            $"Reloaded source '{sourceId}': {report.Loaded.Count} plugin(s) activated, " +
            $"{report.Failed.Count} failure(s).");
        return report;
    }

    /// <summary>Reloads every registered source.</summary>
    public LoadReport ReloadAllSources()
    {
        var loaded = new List<string>();
        var failed = new List<PluginFailure>();

        foreach (var sourceId in SourceIds)
        {
            var report = ReloadSource(sourceId);
            loaded.AddRange(report.Loaded);
            failed.AddRange(report.Failed);
        }

        return new LoadReport(loaded, failed);
    }

    /// <summary>
    /// Discovers from every source until no new ids appear. Sources are evaluated after the
    /// application phase, so their children share the host's dependency graph and ordering.
    /// </summary>
    private void RunPendingSources(List<PluginFailure> failures)
    {
        for (var pass = 0; pass < 16; pass++)
        {
            List<SourceRegistration> registrations;
            lock (_gate)
            {
                registrations = [.. _sources.Values];
            }

            if (registrations.Count == 0)
                return;

            var discovered = new List<(SourceRegistration Registration, PluginDescriptor Descriptor)>();
            foreach (var registration in registrations)
            {
                IEnumerable<PluginDescriptor> descriptors;
                try
                {
                    descriptors = registration.Source.Discover(BuildSourceContext());
                }
                catch (Exception ex)
                {
                    Log.Error(
                        $"Plugin source '{registration.Source.Id}' failed to enumerate: {ex.Message}",
                        ex);
                    continue;
                }

                foreach (var descriptor in descriptors)
                {
                    if (string.IsNullOrWhiteSpace(descriptor.Id))
                    {
                        failures.Add(new PluginFailure(
                            registration.Source.Id,
                            "A source returned a descriptor without an id."));
                        continue;
                    }

                    var key = $"{registration.Source.Id}::{descriptor.Id}";
                    lock (_gate)
                    {
                        if (!_processedDescriptors.Add(key))
                            continue;
                    }

                    discovered.Add((registration, descriptor));
                }
            }

            if (discovered.Count == 0)
                return;

            foreach (var (registration, descriptor) in discovered)
            {
                if (string.IsNullOrWhiteSpace(descriptor.ApiVersion))
                {
                    const string reason = "A plugin descriptor must declare its ApiVersion.";
                    Log.Warn($"Rejected plugin '{descriptor.Id}': {reason}");
                    failures.Add(new PluginFailure(descriptor.Id, reason));
                    continue;
                }

                if (descriptor.Lifetime == PluginLifetime.Application)
                {
                    var reason =
                        $"Source '{registration.Source.Id}' may only discover reloadable plugins; " +
                        "application-lifetime plugins must be in the initial candidate set.";
                    Log.Warn($"Rejected plugin '{descriptor.Id}': {reason}");
                    failures.Add(new PluginFailure(descriptor.Id, reason));
                    continue;
                }

                lock (_gate)
                {
                    if (_active.ContainsKey(descriptor.Id))
                    {
                        Log.Debug(
                            $"Source '{registration.Source.Id}' returned already active plugin " +
                            $"'{descriptor.Id}'; ignoring.");
                        continue;
                    }

                    _candidates.TryAdd(
                        descriptor.Id,
                        descriptor.WithDefaults(registration.Source.Id));
                }
            }
        }
    }

    private IPluginSourceContext BuildSourceContext()
    {
        IReadOnlyCollection<string> loadedIds;
        lock (_gate)
        {
            loadedIds = [.. _active.Keys];
        }

        return new SourceContext(
            Options.SharedPluginDirectory,
            loadedIds,
            Log);
    }

    private static IEnumerable<string> EnumeratePluginAssemblies(string directory)
    {
        var files = new List<string>();
        files.AddRange(Directory.EnumerateFiles(directory, "*.dll", SearchOption.TopDirectoryOnly));

        foreach (var subdirectory in Directory.EnumerateDirectories(directory))
            files.AddRange(Directory.EnumerateFiles(subdirectory, "*.dll", SearchOption.TopDirectoryOnly));

        files.Sort(StringComparer.OrdinalIgnoreCase);
        return files;
    }

    private bool IsAssemblyApiCompatible(string declaredApiVersion, string assemblyPath)
    {
        if (string.IsNullOrWhiteSpace(declaredApiVersion) || !Options.EnforceApiVersion)
            return true;

        if (PluginApi.IsCompatible(declaredApiVersion))
            return true;

        Log.Warn(
            $"Skipping '{Path.GetFileName(assemblyPath)}': built for plugin API {declaredApiVersion}, " +
            $"host provides {PluginApi.Version}.");
        return false;
    }
    // -----------------------------------------------------------------------
    //  Contract ownership and contexts
    // -----------------------------------------------------------------------

    /// <summary>All known plugins, active or pending, in a stable order. Callers may hold the gate.</summary>
    private List<PluginDescriptor> KnownDescriptors() =>
    [
        .. _active.Values
            .OrderBy(plugin => plugin.ActivationOrder)
            .Select(plugin => plugin.Descriptor),
        .. _candidates.Values.OrderBy(descriptor => descriptor.Id, StringComparer.Ordinal)
    ];

    private ContractOwnership PlanOwnership()
    {
        lock (_gate)
        {
            return ContractOwnership.Plan(KnownDescriptors(), _contracts, _references);
        }
    }

    /// <summary>
    /// The contract context a plugin owns, by lifetime. An application-lifetime plugin's context is a
    /// <see cref="RootContractContext"/>, which is a different type on purpose: nothing in the manager
    /// can unload or replace it.
    /// </summary>
    private ContractContext? AcquireContractContext(
        PluginDescriptor descriptor,
        IReadOnlyDictionary<string, PluginDescriptor> universe) =>
        descriptor.Lifetime == PluginLifetime.Application
            ? AcquireRootContext(descriptor, universe)
            : AcquirePluginContractContext(descriptor, universe);

    private RootContractContext? AcquireRootContext(
        PluginDescriptor descriptor,
        IReadOnlyDictionary<string, PluginDescriptor> universe)
    {
        if (descriptor.Contracts.Count == 0)
            return null;

        var ancestors = ResolveContractChain(descriptor, own: null, universe);

        lock (_gate)
        {
            if (_rootContexts.TryGetValue(descriptor.Id, out var existing))
                return existing;

            if (_contractRootsFrozen)
            {
                // Late application plugins are rejected before activation; this is a guard, not a
                // policy branch. A new root would invalidate every subtree already built on it.
                throw new InvalidOperationException(
                    $"Plugin '{descriptor.Id}' would become a contract root after the root was frozen.");
            }

            if (!TryCollectContractFiles(descriptor, out var files))
                return null;

            var context = new RootContractContext(
                descriptor.Id,
                files,
                ancestors,
                message => Log.Warn(message));

            _rootContexts[descriptor.Id] = context;

            Log.Debug(
                $"Created root contract context '{descriptor.Id}' ({files.Count} contract(s)).");
            return context;
        }
    }

    private PluginContractContext? AcquirePluginContractContext(
        PluginDescriptor descriptor,
        IReadOnlyDictionary<string, PluginDescriptor> universe)
    {
        if (descriptor.Contracts.Count == 0)
            return null;

        var ancestors = ResolveContractChain(descriptor, own: null, universe);

        lock (_gate)
        {
            if (_pluginContexts.TryGetValue(descriptor.Id, out var existing))
                return existing;

            if (!TryCollectContractFiles(descriptor, out var files))
                return null;

            var context = new PluginContractContext(
                descriptor.Id,
                files,
                ancestors,
                message => Log.Warn(message));

            _pluginContexts[descriptor.Id] = context;

            Log.Debug(
                $"Created plugin contract context '{descriptor.Id}' ({files.Count} contract(s)).");
            return context;
        }
    }

    private bool TryCollectContractFiles(
        PluginDescriptor descriptor,
        out List<KeyValuePair<string, string>> files)
    {
        files = [];
        foreach (var name in descriptor.Contracts)
        {
            if (_contracts.TryGet(name, out var contract))
                files.Add(new KeyValuePair<string, string>(name, contract.Path));
        }

        if (files.Count > 0)
            return true;

        Log.Warn(
            $"Plugin '{descriptor.Id}' publishes {descriptor.Contracts.Count} contract(s) " +
            "but none is deployed; its consumers will fail to resolve them.");
        return false;
    }

    /// <summary>
    /// The contract contexts a plugin resolves through, in order: its own, then each ancestor's
    /// dependency-first. <paramref name="universe"/> is every descriptor that may take part in this
    /// activation, because a plugin being (re)activated is not in the active set yet.
    /// </summary>
    private List<ContractContext> ResolveContractChain(
        PluginDescriptor descriptor,
        ContractContext? own,
        IReadOnlyDictionary<string, PluginDescriptor> universe)
    {
        var chain = new List<ContractContext>();
        if (own is not null)
            chain.Add(own);

        foreach (var ancestor in ContractOwnership.AncestorPlugins(descriptor.Id, universe))
        {
            lock (_gate)
            {
                if (_rootContexts.TryGetValue(ancestor, out var root))
                {
                    chain.Add(root);
                    continue;
                }

                if (_pluginContexts.TryGetValue(ancestor, out var plugin))
                    chain.Add(plugin);
            }
        }

        return chain;
    }

    /// <summary>
    /// Unloads the context a reloadable publisher owns; its consumers are already gone by then.
    /// <para>
    /// There is deliberately no counterpart for a root: a root context is not collectible, is not in
    /// any release path, and can only disappear when the process does.
    /// </para>
    /// </summary>
    private void ReleasePluginContractContext(string pluginId)
    {
        PluginContractContext? context;

        lock (_gate)
        {
            if (!_pluginContexts.Remove(pluginId, out context))
                return;
        }

        context.Unload();

        if (Options.VerifyUnload)
        {
            lock (_gate)
            {
                _pendingUnload.Add(new PendingUnload(
                    $"contracts of '{pluginId}'",
                    new WeakReference(context)));
            }
        }

        Log.Debug($"Unloaded contract context '{pluginId}'; its next activation reads from disk.");
    }

    /// <summary>
    /// Drops the bookkeeping entry for a root context whose application plugin failed or was rolled
    /// back. A root context is non-collectible, so it cannot be unloaded; simply forgetting it keeps
    /// <see cref="ContractContexts"/> and <see cref="PublisherOf"/> from reporting a publisher that
    /// is not active.
    /// </summary>
    private void ForgetRootContractContext(string pluginId)
    {
        lock (_gate)
        {
            if (_rootContexts.Remove(pluginId))
                Log.Debug($"Forgot root contract context '{pluginId}' of a failed application plugin.");
        }
    }

    /// <summary>
    /// Seals the root of the contract tree once every application-lifetime plugin is loaded.
    /// <para>
    /// The root is the host itself plus the application plugins. Their contexts are non-collectible,
    /// so the type identities at the root are fixed for the process: a reloadable subtree can be torn
    /// down and rebuilt underneath it without the root ever changing. This is the structural reason an
    /// application plugin may not reference a contract published by a reloadable plugin.
    /// </para>
    /// </summary>
    private void FreezeContractRoots(IReadOnlyCollection<PluginDescriptor> applicationCandidates)
    {
        var roots = new List<string> { "host" };

        lock (_gate)
        {
            roots.AddRange(_active.Values
                .Where(plugin => plugin.Lifetime == PluginLifetime.Application)
                .OrderBy(plugin => plugin.ActivationOrder)
                .Select(plugin => plugin.Id));

            _contractRoots = roots;
            _contractRootsFrozen = true;
        }

        Log.Info($"Contract roots frozen: {string.Join(", ", roots)}.");

        // An application candidate that failed to load leaves a hole in the root. Report it plainly:
        // the tree below it will keep working, but nothing may later take its place.
        foreach (var candidate in applicationCandidates)
        {
            if (!IsLoaded(candidate.Id))
            {
                Log.Warn(
                    $"Application plugin '{candidate.Id}' failed, so it is not part of the frozen contract root.");
            }
        }
    }

    /// <summary>Rescans the deployment folder and returns the contracts whose identity changed.</summary>
    public IReadOnlyCollection<string> RefreshContracts() => _contracts.Refresh();

    /// <summary>
    /// Applies changed contracts to the reloadable part of the tree: each changed contract's publisher
    /// is reloaded, which brings its whole dependent subtree back.
    /// <para>
    /// Changes to a root contract are reported but never acted on. That is not a refused operation -
    /// a root has no update operation at all; the only way to change it is to restart the host.
    /// </para>
    /// </summary>
    public ContractUpdateReport ReloadChangedContracts()
    {
        ThrowIfShutdown();

        var changed = _contracts.Refresh();
        if (changed.Count == 0)
            return new ContractUpdateReport([], [], [], [], []);

        var ownership = PlanOwnership();
        var rootChanged = new List<string>();
        var unpublished = new List<string>();
        var owners = new List<string>();

        foreach (var contract in changed)
        {
            var owner = ownership.OwnerOf(contract);

            if (owner is null)
            {
                unpublished.Add(contract);
                Log.Warn(
                    $"Deployed contract '{contract}' changed but is not published by any known plugin.");
                continue;
            }

            var descriptor = Describe(owner);
            if (descriptor is null)
            {
                Log.Debug(
                    $"Contract '{contract}' changed, but its publisher '{owner}' is not active; " +
                    "the next activation will read the new deployment.");
                continue;
            }

            if (descriptor.Lifetime == PluginLifetime.Application)
            {
                rootChanged.Add(contract);
                Log.Warn(
                    $"Contract '{contract}' belongs to the frozen root (publisher '{owner}'). " +
                    "A root contract can only be changed by restarting the host.");
                continue;
            }

            owners.Add(owner);
        }

        owners = [.. owners.Distinct(StringComparer.Ordinal)];
        var failures = new List<PluginFailure>();

        if (owners.Count > 0)
            failures.AddRange(ReloadSet(owners, $"contract update of {string.Join(", ", owners)}").Failed);

        Log.Info(
            $"Contract refresh: {changed.Count} contract(s) changed, " +
            $"{owners.Count} publisher(s) reloaded, {rootChanged.Count} in the frozen root, " +
            $"{failures.Count} failure(s).");

        return new ContractUpdateReport([.. changed], owners, rootChanged, unpublished, failures);
    }

    // -----------------------------------------------------------------------
    //  Loading
    // -----------------------------------------------------------------------

    /// <summary>
    /// Loads every pending candidate in dependency order.
    /// <para>
    /// On the first call, application-lifetime candidates are loaded and enabled before any
    /// reloadable plugin is activated. Later calls only consider reloadable candidates, because an
    /// application plugin added after startup would not have been part of the host's own startup
    /// sequence.
    /// </para>
    /// </summary>
    public LoadReport LoadAll()
    {
        ThrowIfShutdown();

        var loaded = new List<string>();
        var failures = new List<PluginFailure>();

        List<PluginDescriptor> candidates;
        lock (_gate)
        {
            candidates = [.. _candidates.Values];
        }

        var application = candidates
            .Where(candidate =>
                candidate.Lifetime == PluginLifetime.Application &&
                !IsLoaded(candidate.Id))
            .ToList();

        if (!_initialized)
        {
            LoadApplicationPlugins(application, candidates, loaded, failures);

            lock (_gate)
            {
                _initialized = true;
            }

            // The application phase is over: seal the root of the contract tree so that no reloadable
            // subtree can ever replace a contract an application plugin resolves.
            FreezeContractRoots(application);
        }
        else
        {
            foreach (var candidate in application)
            {
                failures.Add(new PluginFailure(
                    candidate.Id,
                    "Application-lifetime plugins must be added before the first load."));
            }
        }

        // Sources registered by application plugins during load are evaluated before any
        // reloadable plugin, so their children and the host's candidates share one graph.
        RunPendingSources(failures);

        lock (_gate)
        {
            candidates = [.. _candidates.Values];
        }

        var regular = candidates
            .Where(candidate =>
                candidate.Lifetime == PluginLifetime.Reloadable &&
                !IsLoaded(candidate.Id))
            .ToList();

        LoadReloadablePlugins(regular, loaded, failures);

        ReportOwnershipFailures(failures);

        if (loaded.Count > 0)
            RaiseChanged();

        return new LoadReport(loaded, failures);
    }

    /// <summary>
    /// Reports the ownership failures of the plugins about to be activated and returns their ids.
    /// <para>
    /// A plugin whose contract reference graph is unsound is never activated: it would either bind a
    /// type identity the host cannot account for, or contribute to a point that is not its own. The
    /// failure is logged here because the plugin never gets a chance to log anything itself.
    /// </para>
    /// </summary>
    private HashSet<string> ReportUnsoundPlugins(
        ContractOwnership ownership,
        IReadOnlyDictionary<string, PluginDescriptor> byId,
        List<PluginFailure> failures)
    {
        var blocked = new HashSet<string>(StringComparer.Ordinal);

        foreach (var failure in ownership.Failures.Where(item => byId.ContainsKey(item.PluginId)))
        {
            failures.Add(failure);
            blocked.Add(failure.PluginId);
            Log.Warn($"Plugin '{failure.PluginId}' was not activated: {failure.Reason}");
        }

        return blocked;
    }

    /// <summary>
    /// Reports ownership problems that are not tied to any single activation, so they stay visible
    /// even when the affected plugins are already active and will not activate again this pass.
    /// </summary>
    private void ReportOwnershipFailures(List<PluginFailure> failures)
    {
        foreach (var failure in PlanOwnership().Failures)
        {
            if (failures.Any(existing =>
                    string.Equals(existing.PluginId, failure.PluginId, StringComparison.Ordinal) &&
                    string.Equals(existing.Reason, failure.Reason, StringComparison.Ordinal)))
            {
                continue;
            }

            failures.Add(failure);
            Log.Warn(failure.Reason);
        }
    }

    private void LoadApplicationPlugins(
        IReadOnlyList<PluginDescriptor> candidates,
        IReadOnlyList<PluginDescriptor> allCandidates,
        List<string> loaded,
        List<PluginFailure> failures)
    {
        if (candidates.Count == 0)
            return;

        var byId = candidates.ToDictionary(candidate => candidate.Id, StringComparer.Ordinal);

        // Application plugins are planned against the full candidate set so a dependency on a
        // reloadable plugin is reported as the lifetime-rule violation it is, not as "missing".
        var plan = DependencyResolver.Resolve(
            candidates,
            SnapshotAvailable(allCandidates),
            Options.EnforceApiVersion);

        failures.AddRange(plan.Failures);

        // Ownership has to be resolved before the first activation: a contract type identity is
        // created once and cannot be corrected afterwards. A plugin with an unsound reference graph
        // is reported and never activated - running it would create exactly the identity the check
        // exists to prevent.
        var blocked = ReportUnsoundPlugins(PlanOwnership(), byId, failures);

        var enabled = new List<PluginRuntime>();
        foreach (var descriptor in plan.Order)
        {
            if (blocked.Contains(descriptor.Id))
                continue;

            if (CheckDependencies(descriptor) is { } problem)
            {
                failures.Add(new PluginFailure(descriptor.Id, problem));
                continue;
            }

            var plugin = Activate(byId[descriptor.Id], application: true, SnapshotAvailable(allCandidates), out var error);
            if (plugin is null)
            {
                failures.Add(new PluginFailure(descriptor.Id, error ?? "Activation failed."));
                continue;
            }

            loaded.Add(plugin.Id);
            enabled.Add(plugin);
        }

        // OnEnable runs only after every application plugin has been loaded and activated.
        foreach (var plugin in enabled)
        {
            // A previous OnEnable failure rolls back that plugin and its dependents. Skip them.
            if (!IsLoaded(plugin.Id))
                continue;

            try
            {
                ((IApplicationPlugin)plugin.Instance).OnEnable();
            }
            catch (Exception ex)
            {
                Log.Error($"Plugin '{plugin.Id}' failed during OnEnable: {ex.Message}", ex);
                failures.Add(new PluginFailure(plugin.Id, $"OnEnable failed: {ex.Message}"));
                RollbackApplicationPlugin(plugin, loaded);
            }
        }
    }

    private void LoadReloadablePlugins(
        IReadOnlyList<PluginDescriptor> candidates,
        List<string> loaded,
        List<PluginFailure> failures)
    {
        if (candidates.Count == 0)
            return;

        var byId = candidates.ToDictionary(candidate => candidate.Id, StringComparer.Ordinal);

        var plan = DependencyResolver.Resolve(
            candidates,
            SnapshotAvailable(candidates),
            Options.EnforceApiVersion);

        failures.AddRange(plan.Failures);

        var blocked = ReportUnsoundPlugins(PlanOwnership(), byId, failures);

        foreach (var descriptor in plan.Order)
        {
            if (blocked.Contains(descriptor.Id))
                continue;

            if (CheckDependencies(descriptor) is { } problem)
            {
                failures.Add(new PluginFailure(descriptor.Id, problem));
                continue;
            }

            var plugin = Activate(byId[descriptor.Id], application: false, SnapshotAvailable(candidates), out var error);
            if (plugin is null)
            {
                failures.Add(new PluginFailure(descriptor.Id, error ?? "Activation failed."));
                continue;
            }

            loaded.Add(plugin.Id);
        }
    }

    private IReadOnlyDictionary<string, PluginDescriptor> SnapshotAvailable(
        IEnumerable<PluginDescriptor> candidates)
    {
        var available = new Dictionary<string, PluginDescriptor>(StringComparer.Ordinal);

        lock (_gate)
        {
            foreach (var plugin in _active.Values)
                available[plugin.Id] = plugin.Descriptor;
        }

        foreach (var candidate in candidates)
            available[candidate.Id] = candidate;

        return available;
    }

    private string? CheckDependencies(PluginDescriptor descriptor)
    {
        lock (_gate)
        {
            foreach (var dependency in descriptor.Dependencies)
            {
                if (!_active.TryGetValue(dependency.Id, out var provider))
                {
                    // An optional dependency is a probe: absent is a valid state, and the plugin is
                    // expected to check Describe/GetDependency at activation time.
                    if (dependency.Optional)
                        continue;

                    return $"Dependency '{dependency.Id}' is not loaded; it failed or was unloaded.";
                }

                if (descriptor.Lifetime == PluginLifetime.Application &&
                    provider.Lifetime != PluginLifetime.Application)
                {
                    return
                        $"Application-lifetime plugin '{descriptor.Id}' cannot depend on " +
                        $"reloadable plugin '{dependency.Id}'.";
                }

                if (DependencyResolver.VersionProblem(provider.Descriptor, dependency) is { } problem)
                    return problem;
            }
        }

        return null;
    }

    private PluginRuntime? Activate(
        PluginDescriptor descriptor,
        bool application,
        IReadOnlyDictionary<string, PluginDescriptor> universe,
        out string? error)
    {
        lock (_activationGate)
        {
            // A concurrent Shutdown may have won the race while this caller waited for the
            // activation gate. Reuse the same shutdown rejection as the public entry points.
            ThrowIfShutdown();

            error = null;
            PluginContext? context = null;
            PluginLoadContext? loadContext = null;
            ContractContext? ownContracts = null;

            try
            {
                lock (_gate)
                {
                    if (_active.ContainsKey(descriptor.Id))
                        throw new InvalidOperationException($"Plugin '{descriptor.Id}' is already loaded.");
                }

                // The context exists before the instance: it is a constructor dependency, not a
                // parameter handed to a separate activation method.
                context = new PluginContext(descriptor, this, Log);

                if (descriptor.Factory is null)
                    ownContracts = AcquireContractContext(descriptor, universe);

                var instance = CreateInstance(descriptor, context, ownContracts, universe, ref loadContext);

                if (application && instance is not IApplicationPlugin)
                {
                    throw new InvalidOperationException(
                        "An application-lifetime plugin must implement IApplicationPlugin.");
                }

                if (application)
                    ((IApplicationPlugin)instance).OnLoad();

                instance.Activate();

                var loaded = new PluginRuntime(
                    descriptor,
                    instance,
                    context,
                    loadContext,
                    Interlocked.Increment(ref _sequence));

                lock (_gate)
                {
                    if (_shutdown)
                        throw new InvalidOperationException("The plugin manager has been shut down.");

                    if (!_active.TryAdd(descriptor.Id, loaded))
                        throw new InvalidOperationException($"Plugin '{descriptor.Id}' is already loaded.");

                    _candidates.Remove(descriptor.Id);
                }

                var via = descriptor.FromLoader
                    ? $" via source '{descriptor.SourceId}'"
                    : string.Empty;
                var contractVia = ownContracts is null
                    ? string.Empty
                    : $", publishes {ownContracts.Names.Count} contract(s)" +
                      (ownContracts is RootContractContext ? " (root)" : string.Empty);

                Log.Info($"Loaded plugin '{descriptor.Id}' ({descriptor.Lifetime}){via}{contractVia}.");
                return loaded;
            }
            catch (Exception ex)
            {
                context?.Dispose();
                loadContext?.Unload();

                // Only roll back a contract context acquired by this attempt, and never while the
                // plugin is active (for example a reentrant activation that committed first).
                if (ownContracts is not null && !IsLoaded(descriptor.Id))
                {
                    if (ownContracts is RootContractContext)
                        ForgetRootContractContext(descriptor.Id);
                    else
                        ReleasePluginContractContext(descriptor.Id);
                }

                error = ex.Message;
                Log.Error($"Failed to load plugin '{descriptor.Id}': {ex.Message}", ex);
                return null;
            }
        }
    }

    private IPlugin CreateInstance(
        PluginDescriptor descriptor,
        IPluginContext context,
        ContractContext? ownContracts,
        IReadOnlyDictionary<string, PluginDescriptor> universe,
        ref PluginLoadContext? loadContext)
    {
        if (descriptor.Factory is { } factory)
            return factory(context) ?? throw new InvalidOperationException("The plugin factory returned null.");

        var path = descriptor.AssemblyPath
            ?? throw new InvalidOperationException("Descriptor has neither a factory nor an assembly path.");

        loadContext = new PluginLoadContext(
            descriptor.Id,
            path,
            ResolveContractChain(descriptor, ownContracts, universe));
        var assembly = loadContext.LoadFromAssemblyPath(path);
        var entry = FindEntryType(assembly, descriptor.Id)
            ?? throw new InvalidOperationException(
                $"No IPlugin entry type in '{Path.GetFileName(path)}'.");

        // One obvious construction contract. A parameterless fallback would silently create an
        // instance that never saw its scope, which is the state constructor injection removes.
        var constructor = entry.GetConstructor([typeof(IPluginContext)])
            ?? throw new InvalidOperationException(
                $"Plugin entry type '{entry.FullName}' must declare a public constructor " +
                $"taking {nameof(IPluginContext)}.");

        try
        {
            return (IPlugin)constructor.Invoke([context]);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            // Report the plugin's own exception, not the reflection wrapper.
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static Type? FindEntryType(Assembly assembly, string expectedPluginId)
    {
        Type?[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types;
        }
        catch (Exception ex) when (IsMissingDependency(ex))
        {
            return null;
        }

        var attributed = new List<(Type Type, PluginAttribute Attribute)>();
        var unmarked = new List<Type>();

        foreach (var type in types)
        {
            if (type is null || type.IsAbstract || type.IsInterface)
                continue;

            try
            {
                if (!typeof(IPlugin).IsAssignableFrom(type))
                    continue;

                var attribute = type.GetCustomAttribute<PluginAttribute>();
                if (attribute is not null)
                    attributed.Add((type, attribute));
                else
                    unmarked.Add(type);
            }
            catch (Exception ex) when (IsMissingDependency(ex))
            {
                // The type cannot implement IPlugin in this host if its dependencies are missing.
            }
        }

        if (attributed.Count > 1)
        {
            throw new InvalidOperationException(
                $"Assembly '{assembly.GetName().Name}' declares {attributed.Count} [Plugin] entry types " +
                $"({string.Join(", ", attributed.Select(item => item.Type.FullName))}); the entry point is ambiguous.");
        }

        if (attributed.Count == 1)
        {
            var (type, attribute) = attributed[0];

            if (!string.Equals(attribute.Id, expectedPluginId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Plugin entry type '{type.FullName}' declares id '{attribute.Id}', but the assembly " +
                    $"metadata declares '{expectedPluginId}'.");
            }

            return type;
        }

        if (unmarked.Count > 1)
        {
            throw new InvalidOperationException(
                $"Assembly '{assembly.GetName().Name}' has {unmarked.Count} IPlugin types and none is marked " +
                "with [Plugin], so the entry point is ambiguous.");
        }

        return unmarked.FirstOrDefault();
    }

    private static bool IsMissingDependency(Exception ex) =>
        ex is FileNotFoundException or FileLoadException or TypeLoadException
            or BadImageFormatException or NotSupportedException;

    // -----------------------------------------------------------------------
    //  Unload / reload / shutdown
    // -----------------------------------------------------------------------

    /// <summary>
    /// Unloads a plugin and every loaded plugin that depends on it. The unload is refused if the
    /// target or any dependent is application-lifetime. Dependents are disposed before their
    /// dependencies because the closure is ordered by reverse activation order.
    /// </summary>
    public bool Unload(string pluginId)
    {
        ThrowIfShutdown();

        List<PluginRuntime> doomed;
        lock (_gate)
        {
            if (!_active.ContainsKey(pluginId))
                return false;

            doomed = DependentsClosure(pluginId);

            if (doomed.FirstOrDefault(plugin => plugin.Lifetime == PluginLifetime.Application) is { } blocked)
            {
                Log.Warn(
                    $"Cannot unload '{pluginId}': application-lifetime plugin '{blocked.Id}' " +
                    "is the target or depends on it.");
                return false;
            }
        }

        if (doomed.Count > 1)
        {
            Log.Info(
                $"Unloading '{pluginId}' also unloads {doomed.Count - 1} dependent plugin(s).");
        }

        UnloadPlugins(doomed, $"unload of '{pluginId}'");
        return true;
    }

    /// <summary>
    /// Hot reloads a plugin and its reloadable dependents.
    /// <para>
    /// The unit is the plugin's own subtree: it leaves together with everything that depends on it,
    /// while its ancestors stay activated. That is what lets a plugin republish its contracts without
    /// disturbing the contract identities its dependencies established.
    /// </para>
    /// </summary>
    public bool Reload(string pluginId)
    {
        ThrowIfShutdown();

        lock (_gate)
        {
            if (_active.TryGetValue(pluginId, out var target) &&
                target.Lifetime == PluginLifetime.Application)
            {
                Log.Warn($"Plugin '{pluginId}' is application-lifetime and cannot be reloaded.");
                return false;
            }
        }

        // Reloading a plugin republishes its contracts, so the deployment folder is rescanned first:
        // the new context is created from whatever is deployed now.
        _contracts.Refresh();

        var report = ReloadSet([pluginId], $"reload of '{pluginId}'");
        return report.Loaded.Contains(pluginId);
    }

    /// <summary>
    /// Unloads every plugin in the subtree of <paramref name="pluginIds"/> (the targets plus their
    /// dependents) and activates the same descriptors again.
    /// <para>
    /// A target's contract context is dropped with it and recreated on activation, so a redeployed
    /// contract takes effect for the whole subtree. Ancestors are never touched, because a plugin
    /// only publishes its own contracts.
    /// </para>
    /// </summary>
    private LoadReport ReloadSet(IReadOnlyCollection<string> pluginIds, string reason)
    {
        List<PluginRuntime> doomed;
        List<PluginDescriptor> candidates;

        lock (_gate)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);

            foreach (var pluginId in pluginIds)
            {
                if (!_active.ContainsKey(pluginId))
                {
                    Log.Debug(
                        $"'{pluginId}' is not active; a later LoadAll will activate it from the current deployment.");
                    continue;
                }

                foreach (var runtime in DependentsClosure(pluginId))
                    ids.Add(runtime.Id);
            }

            if (ids.Count == 0)
                return new LoadReport([], []);

            doomed = [.. ids
                .Select(id => _active[id])
                .OrderByDescending(plugin => plugin.ActivationOrder)];

            if (doomed.FirstOrDefault(plugin => plugin.Lifetime == PluginLifetime.Application) is { } blocked)
            {
                var failure = new PluginFailure(
                    blocked.Id,
                    $"Cannot reload because application-lifetime plugin '{blocked.Id}' is the target " +
                    "or depends on it.");
                Log.Warn(failure.Reason);
                return new LoadReport([], [failure]);
            }

            // Ascending activation order is dependency-first; activation uses this order.
            candidates = [.. doomed
                .OrderBy(plugin => plugin.ActivationOrder)
                .Select(plugin => plugin.Descriptor)];
        }

        UnloadPlugins(doomed, reason);

        // A reload set is an in-flight activation: its descriptors must be visible in the candidate
        // set while they activate, otherwise GetDependency cannot find the requester and the
        // ownership audit silently skips the reloaded plugins. Activation removes a descriptor from
        // the candidate set once it is active again; failed descriptors stay as candidates for a
        // later retry.
        lock (_gate)
        {
            foreach (var candidate in candidates)
                _candidates.TryAdd(candidate.Id, candidate);
        }

        var loaded = new List<string>();
        var failures = new List<PluginFailure>();
        LoadReloadablePlugins(candidates, loaded, failures);

        foreach (var failure in failures)
            Log.Warn($"Reload of '{failure.PluginId}' failed: {failure.Reason}");

        if (loaded.Count > 0)
            RaiseChanged();

        return new LoadReport(loaded, failures);
    }

    /// <summary>
    /// Unloads all reloadable plugins, then runs application shutdown callbacks in reverse
    /// dependency order and disposes their contexts. Idempotent.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Shutdown()
    {
        List<PluginRuntime> regular;
        List<PluginRuntime> application;

        lock (_gate)
        {
            if (_shutdown)
                return;

            _shutdown = true;
            regular = [.. _active.Values
                .Where(plugin => plugin.Lifetime == PluginLifetime.Reloadable)
                .OrderByDescending(plugin => plugin.ActivationOrder)];

            application = [.. _active.Values
                .Where(plugin => plugin.Lifetime == PluginLifetime.Application)
                .OrderByDescending(plugin => plugin.ActivationOrder)];

            _candidates.Clear();
            _sources.Clear();
            _processedDescriptors.Clear();
        }

        UnloadPlugins(regular, "shutdown");

        foreach (var plugin in application)
        {
            try
            {
                ((IApplicationPlugin)plugin.Instance).OnHostShutdown();
            }
            catch (Exception ex)
            {
                Log.Error(
                    $"Plugin '{plugin.Id}' failed during OnHostShutdown: {ex.Message}",
                    ex);
            }
        }

        if (application.Count > 0)
        {
            lock (_gate)
            {
                foreach (var plugin in application)
                    _active.Remove(plugin.Id);
            }

            foreach (var plugin in application)
                TearDown(plugin);

            foreach (var plugin in application)
                Log.Info($"Unloaded plugin '{plugin.Id}' (shutdown).");
        }

        List<IDisposable> hostContributions;
        lock (_gate)
        {
            hostContributions = [.. _hostContributions];
            _hostContributions.Clear();
        }

        for (var i = hostContributions.Count - 1; i >= 0; i--)
        {
            try
            {
                hostContributions[i].Dispose();
            }
            catch (Exception ex)
            {
                Log.Error($"Error withdrawing a host contract: {ex.Message}", ex);
            }
        }

        ReleaseRemainingContractContexts();
        RaiseChanged();
    }

    /// <summary>
    /// Drops the collectible contract contexts that survived their publisher at shutdown.
    /// <para>
    /// Root contexts are not collectible and are simply forgotten: they are the root of the tree, so
    /// there is no unload step for them - the process is what ends them.
    /// </para>
    /// </summary>
    private void ReleaseRemainingContractContexts()
    {
        List<KeyValuePair<string, PluginContractContext>> owners;
        lock (_gate)
        {
            owners = [.. _pluginContexts];
            _pluginContexts.Clear();
            _rootContexts.Clear();
        }

        foreach (var (pluginId, context) in owners)
        {
            Log.Debug($"Releasing contract context '{pluginId}' at shutdown.");
            context.Unload();

            if (Options.VerifyUnload)
            {
                lock (_gate)
                {
                    _pendingUnload.Add(new PendingUnload(
                        $"contracts of '{pluginId}'",
                        new WeakReference(context)));
                }
            }
        }
    }

    /// <summary>Ordered dependents-first: the target and every loaded plugin that transitively depends on it.</summary>
    private List<PluginRuntime> DependentsClosure(string pluginId)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal) { pluginId };
        bool added;

        do
        {
            added = false;

            foreach (var plugin in _active.Values)
            {
                if (plugin.Descriptor.Dependencies.Any(dependency => ids.Contains(dependency.Id)) &&
                    ids.Add(plugin.Id))
                {
                    added = true;
                }
            }
        }
        while (added);

        return [.. _active.Values
            .Where(plugin => ids.Contains(plugin.Id))
            .OrderByDescending(plugin => plugin.ActivationOrder)];
    }

    private void UnloadPlugins(IReadOnlyList<PluginRuntime> plugins, string reason)
    {
        if (plugins.Count == 0)
            return;

        lock (_gate)
        {
            foreach (var plugin in plugins)
                _active.Remove(plugin.Id);
        }

        foreach (var plugin in plugins)
            TearDown(plugin);

        foreach (var plugin in plugins)
            Log.Info($"Unloaded plugin '{plugin.Id}' ({reason}).");

        RaiseChanged();
    }

    private void RollbackApplicationPlugin(PluginRuntime failed, List<string> loaded)
    {
        List<PluginRuntime> doomed;

        lock (_gate)
        {
            var ids = DependentsClosure(failed.Id)
                .Where(plugin => plugin.Lifetime == PluginLifetime.Application)
                .Select(plugin => plugin.Id)
                .ToHashSet(StringComparer.Ordinal);

            doomed = [.. _active.Values
                .Where(plugin => ids.Contains(plugin.Id))
                .OrderByDescending(plugin => plugin.ActivationOrder)];

            foreach (var plugin in doomed)
                _active.Remove(plugin.Id);
        }

        foreach (var plugin in doomed)
        {
            loaded.Remove(plugin.Id);
            TearDown(plugin);
            Log.Warn($"Rolled back application plugin '{plugin.Id}' after an enable failure.");
        }

        RaiseChanged();
    }

    private void TearDown(PluginRuntime plugin)
    {
        plugin.Context.Dispose();

        if (plugin.LoadContext is not null)
        {
            plugin.LoadContext.Unload();

            if (Options.VerifyUnload)
            {
                lock (_gate)
                {
                    _pendingUnload.Add(new PendingUnload(
                        plugin.Id,
                        new WeakReference(plugin.LoadContext)));
                }
            }
        }

        ReleasePluginContractContext(plugin.Id);

        if (plugin.Lifetime == PluginLifetime.Application)
            ForgetRootContractContext(plugin.Id);
    }

    private sealed record PendingUnload(string Id, WeakReference ContextReference);

    /// <summary>
    /// Collects unloaded load contexts and returns the ids that survived, which is the signature of
    /// a plugin still referenced by a static, event subscription or cached view.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public IReadOnlyList<string> VerifyUnloaded()
    {
        List<PendingUnload> pending;

        lock (_gate)
        {
            pending = [.. _pendingUnload];
            _pendingUnload.Clear();
        }

        if (pending.Count == 0)
            return [];

        // A contract context can only become unreachable after the plugin contexts that resolved
        // types from it are gone, and those are collected in an earlier pass. Retry a few times so
        // that "leaked" means genuinely rooted rather than "collected one cycle later".
        var alive = new List<PendingUnload>(pending);
        for (var round = 0; round < 5 && alive.Count > 0; round++)
        {
            for (var i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            alive.RemoveAll(entry => !entry.ContextReference.IsAlive);
        }

        var leaked = new List<string>();
        foreach (var entry in alive)
        {
            leaked.Add(entry.Id);
            Log.Warn(
                $"'{entry.Id}' load context is still alive after unload; it holds a leaked reference.");
        }

        return leaked;
    }

    internal void ReportUnloadError(string pluginId, Exception exception) =>
        Log.Error($"Error while unloading plugin '{pluginId}': {exception.Message}", exception);

    private void RaiseChanged() => Changed?.Invoke();

    private void ThrowIfShutdown()
    {
        lock (_gate)
        {
            if (_shutdown)
                throw new InvalidOperationException("The plugin manager has been shut down.");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Dispose()
    {
        Shutdown();

        if (Options.VerifyUnload)
            VerifyUnloaded();
    }

    private sealed class SourceRegistration(IPluginSource source, PluginContext owner)
    {
        public IPluginSource Source { get; } = source;

        public PluginContext Owner { get; } = owner;
    }

    private sealed class SourceContext(
        string sharedContractDirectory,
        IReadOnlyCollection<string> loadedPluginIds,
        IPluginLog log) : IPluginSourceContext
    {
        public string SharedContractDirectory { get; } = sharedContractDirectory;

        public IReadOnlyCollection<string> LoadedPluginIds { get; } = loadedPluginIds;

        public IPluginLog Log { get; } = log;
    }
}
