namespace Layeron.Plugin.Experimental;

/// <summary>
/// Default <see cref="IPluginContext"/>. Every registration is stored in one undo list and replayed
/// in reverse order on dispose. Children are not needed here: the dependency graph is owned by the
/// manager, not nested inside contexts.
/// </summary>
internal sealed class PluginContext : IPluginContext
{
    private readonly List<IDisposable> _undo = [];
    private readonly PluginManager _manager;
    private readonly PluginRegistry _registry;

    public PluginContext(
        PluginDescriptor descriptor,
        PluginManager manager,
        IPluginHostServices services)
    {
        Descriptor = descriptor;
        _manager = manager;
        _registry = new PluginRegistry(this, manager.Points, services, manager);
    }

    public string PluginId => Descriptor.Id;

    public PluginDescriptor Descriptor { get; }

    public IPluginHostServices Services => _registry.Services;

    public IPluginRegistry Registry => _registry;

    public string? PluginDirectory =>
        Descriptor.AssemblyPath is { } path ? Path.GetDirectoryName(path) : null;

    public PluginDescriptor? GetDependency(string pluginId) => _manager.Describe(pluginId, Descriptor.Id);

    public bool IsDisposed { get; private set; }

    internal IDisposable Track(IDisposable disposable)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, $"Plugin '{PluginId}'");
        _undo.Add(disposable);
        return disposable;
    }

    public void Dispose()
    {
        if (IsDisposed)
            return;

        IsDisposed = true;

        for (var i = _undo.Count - 1; i >= 0; i--)
        {
            try
            {
                _undo[i].Dispose();
            }
            catch (Exception ex)
            {
                _manager.ReportUnloadError(PluginId, ex);
            }
        }

        _undo.Clear();
    }
}

/// <summary>The plugin-facing registry; every call is mirrored into the owning context.</summary>
internal sealed class PluginRegistry(
    PluginContext context,
    PointRegistry points,
    IPluginHostServices services,
    PluginManager manager) : IPluginRegistry
{
    public IPluginHostServices Services { get; } = services;

    public IReadOnlyCollection<string> PointIds => points.PointIds;

    public ExtensionPoint<T> DefinePoint<T>(
        string? key = null,
        string? displayName = null,
        ExtensionPointCardinality cardinality = ExtensionPointCardinality.Many)
    {
        ThrowIfDisposed();

        var point = points.DefinePoint<T>(key, displayName, cardinality, context.PluginId);
        context.Track(new Undo(() => points.RemovePoint(point.Id, context.PluginId)));
        return point;
    }

    public ExtensionPoint<T>? GetPoint<T>(string? key = null)
    {
        ThrowIfDisposed();
        return points.GetPoint<T>(key);
    }

    public IDisposable Contribute<T>(T value, string? key = null) =>
        AddContribution(value, key, ExtensionPointCardinality.Many);

    public IDisposable Provide<T>(T value, string? key = null) where T : class =>
        AddContribution(value, key, ExtensionPointCardinality.Single);

    public T? TryGet<T>(string? key = null) where T : class
    {
        ThrowIfDisposed();
        return points.TryGet<T>(key);
    }

    public T Require<T>(string? key = null) where T : class
    {
        ThrowIfDisposed();
        return points.Require<T>(key);
    }

    /// <summary>
    /// Contributes to an existing point, or creates the point implicitly when the caller is the
    /// contract's publisher.
    /// <para>
    /// The publisher rule is what keeps a contribution guaranteed to be withdrawn: a point always
    /// belongs to the plugin that publishes its contract, so it is rebuilt exactly when the
    /// contract's type identity is rebuilt. No further dependency check is needed - naming the
    /// contract type already forces the contributor into the publisher's dependent subtree, and
    /// the manager refuses the plugin otherwise.
    /// </para>
    /// </summary>
    private IDisposable AddContribution<T>(T value, string? key, ExtensionPointCardinality cardinality)
    {
        ThrowIfDisposed();

        var point = points.GetPoint<T>(key);

        if (point is null)
        {
            var id = ExtensionPointIdentity.For<T>(key);
            var publisher = manager.PublisherOf(typeof(T));

            if (!string.Equals(publisher, context.PluginId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Extension point '{id}' is not defined: contract " +
                    $"'{typeof(T).Assembly.GetName().Name}' is published by '{publisher}', so " +
                    $"plugin '{context.PluginId}' cannot create it implicitly. The publisher must " +
                    "define the point first.");
            }

            point = DefinePoint<T>(key, displayName: null, cardinality);
        }
        else
        {
            if (cardinality == ExtensionPointCardinality.Single &&
                point.Cardinality != ExtensionPointCardinality.Single)
            {
                throw new InvalidOperationException(
                    $"Extension point '{point.Id}' is a collection and cannot be used as a single " +
                    "slot; use Contribute<T> or define the point with Single cardinality.");
            }

            // Nothing else to check here: the point's owner is its contract's publisher, and naming
            // the contract type already forces this plugin to depend on that publisher.
        }

        return context.Track(point.Add(value, context.PluginId));
    }

    public IDisposable Track(IDisposable disposable)
    {
        ArgumentNullException.ThrowIfNull(disposable);
        ThrowIfDisposed();
        return context.Track(disposable);
    }

    public IDisposable AddPluginSource(IPluginSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        ThrowIfDisposed();

        if (context.Descriptor.Lifetime != PluginLifetime.Application)
        {
            throw new InvalidOperationException(
                "Only application-lifetime plugins may register a plugin source. A loader owns a " +
                "dynamic child set, so its own lifetime must be fixed for the host lifetime.");
        }

        manager.RegisterSource(source, context);
        return context.Track(new Undo(() => manager.RemoveSource(source)));
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(context.IsDisposed, $"Plugin '{context.PluginId}'");

    private sealed class Undo(Action action) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            action();
        }
    }
}

