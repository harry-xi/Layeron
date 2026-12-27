namespace Layeron.Plugin;

/// <summary>
/// Shared registry of extension points. Host-owned points have a null owner and survive every
/// plugin unload; a point defined by a plugin is removed with that plugin's context.
/// <para>
/// The dictionary key is derived from the contract type, not typed by callers. An optional
/// discriminator selects a second, independent point for the same contract.
/// </para>
/// <para>
/// A point may only be created by the plugin that publishes its contract assembly, which is what
/// keeps a point's lifetime equal to its contract's type identity: a reloadable publisher rebuilds
/// the point together with the contract, and a consumer can never own a point that its own unload
/// would remove while other plugins still contribute to it.
/// </para>
/// </summary>
public sealed class PointRegistry
{
    private readonly Dictionary<string, IExtensionPoint> _points = new(StringComparer.Ordinal);
    private readonly Func<Type, string> _publisherOf;
    private readonly Lock _gate = new();

    /// <summary>Creates a registry that treats every contract type as host-published.</summary>
    public PointRegistry()
        : this(_ => PluginDescriptor.HostSourceId)
    {
    }

    /// <param name="publisherOf">
    /// Maps a contract type to the id of the plugin that publishes its assembly, or
    /// <see cref="PluginDescriptor.HostSourceId"/> for a host-carried assembly.
    /// </param>
    public PointRegistry(Func<Type, string> publisherOf) =>
        _publisherOf = publisherOf ?? throw new ArgumentNullException(nameof(publisherOf));

    /// <summary>Defines a host-owned point.</summary>
    public ExtensionPoint<T> DefinePoint<T>(
        string? key = null,
        string? displayName = null,
        ExtensionPointCardinality cardinality = ExtensionPointCardinality.Many) =>
        DefinePoint<T>(key, displayName, cardinality, ownerPluginId: null);

    internal ExtensionPoint<T> DefinePoint<T>(
        string? key,
        string? displayName,
        ExtensionPointCardinality cardinality,
        string? ownerPluginId)
    {
        lock (_gate)
        {
            var id = ExtensionPointIdentity.For<T>(key);
            var owner = ownerPluginId ?? PluginDescriptor.HostSourceId;
            var publisher = _publisherOf(typeof(T));

            // A point is about a contract's type identity, so only the plugin that publishes that
            // identity may create it. Otherwise a reloadable relative could own a point for a contract
            // it does not own, and unloading it would silently remove other plugins' contributions.
            if (!string.Equals(publisher, owner, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Extension point '{id}' cannot be defined by '{owner}': contract " +
                    $"'{typeof(T).Assembly.GetName().Name}' is published by '{publisher}'.");
            }

            if (_points.TryGetValue(id, out var existing))
            {
                if (existing is not ExtensionPoint<T> typed)
                {
                    throw new InvalidOperationException(
                        $"Extension point '{id}' is already defined with contribution type " +
                        $"'{existing.ContributionType.FullName}' and cannot also be " +
                        $"defined with '{typeof(T).FullName}'.");
                }

                if (typed.Cardinality != cardinality)
                {
                    throw new InvalidOperationException(
                        $"Extension point '{id}' is already defined as {typed.Cardinality} and cannot " +
                        $"be redefined as {cardinality}.");
                }

                return typed;
            }

            var point = new ExtensionPoint<T>(id, displayName, ownerPluginId, cardinality);
            _points[id] = point;
            return point;
        }
    }

    public ExtensionPoint<T>? GetPoint<T>(string? key = null)
    {
        var id = ExtensionPointIdentity.For<T>(key);
        lock (_gate)
        {
            return _points.TryGetValue(id, out var point)
                ? point as ExtensionPoint<T>
                : null;
        }
    }

    /// <summary>
    /// Non-generic lookup by the point id itself. Used by host code that must not reference the
    /// plugin-published contract assembly.
    /// </summary>
    public IExtensionPoint? GetPoint(string id)
    {
        lock (_gate)
        {
            return _points.TryGetValue(id, out var point) ? point : null;
        }
    }

    /// <summary>The single contribution of a contract, or null when the point is absent or empty.</summary>
    public T? TryGet<T>(string? key = null) where T : class =>
        GetPoint<T>(key)?.GetSingle();

    /// <summary>The single contribution of a contract; throws when the point is absent or empty.</summary>
    public T Require<T>(string? key = null) where T : class
    {
        var id = ExtensionPointIdentity.For<T>(key);
        var point = GetPoint<T>(key)
            ?? throw new InvalidOperationException(
                $"Extension point '{id}' is not defined: contract " +
                $"'{typeof(T).Assembly.GetName().Name}' is published by " +
                $"'{_publisherOf(typeof(T))}', which has not defined the point (yet).");

        return point.GetSingle()
            ?? throw new InvalidOperationException(
                $"Extension point '{id}' has no contribution yet.");
    }

    /// <summary>
    /// Provides the single value of a host-root contract: the point must already be defined as a
    /// <see cref="ExtensionPointCardinality.Single"/> slot whose contract is host-carried. This is
    /// the host-side counterpart to a plugin's <see cref="IPluginRegistry.Provide{T}"/>; plugins read
    /// the value through <see cref="TryGet{T}"/> / <see cref="Require{T}"/>.
    /// </summary>
    public IDisposable Provide<T>(T value, string? key = null) where T : class
    {
        ArgumentNullException.ThrowIfNull(value);

        var id = ExtensionPointIdentity.For<T>(key);
        var publisher = _publisherOf(typeof(T));
        if (!string.Equals(publisher, PluginDescriptor.HostSourceId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Extension point '{id}' cannot be provided by the host: contract " +
                $"'{typeof(T).Assembly.GetName().Name}' is published by '{publisher}'.");
        }

        ExtensionPoint<T> point;
        lock (_gate)
        {
            if (!_points.TryGetValue(id, out var existing))
            {
                throw new InvalidOperationException(
                    $"Extension point '{id}' is not defined; call DefinePoint<{typeof(T).Name}> " +
                    "with Single cardinality before providing a host contract.");
            }

            if (existing is not ExtensionPoint<T> typed)
            {
                throw new InvalidOperationException(
                    $"Extension point '{id}' was defined with contribution type " +
                    $"'{existing.ContributionType.FullName}' and cannot be provided with " +
                    $"'{typeof(T).FullName}'.");
            }

            point = typed;
        }

        if (point.Cardinality != ExtensionPointCardinality.Single)
        {
            throw new InvalidOperationException(
                $"Extension point '{id}' is a collection and cannot be used as a single slot; " +
                "define the point with Single cardinality.");
        }

        return point.Add(value, PluginDescriptor.HostSourceId);
    }

    public IReadOnlyCollection<string> PointIds
    {
        get
        {
            lock (_gate)
            {
                return [.. _points.Keys];
            }
        }
    }

    internal void RemovePoint(string id, string? ownerPluginId)
    {
        lock (_gate)
        {
            if (_points.TryGetValue(id, out var point) &&
                string.Equals(point.OwnerPluginId, ownerPluginId, StringComparison.Ordinal))
            {
                _points.Remove(id);
            }
        }
    }
}
