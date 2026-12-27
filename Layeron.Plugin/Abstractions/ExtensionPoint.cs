using System.Reflection;

namespace Layeron.Plugin;

/// <summary>
/// Declares the stable id of an extension point contract. Put it on the contribution interface
/// (or another contract type) so every call site can use the type instead of repeating a string.
/// <para>
/// Without this attribute the point id is derived from the type's full name. The attribute is
/// recommended when the contract is shipped in its own assembly, because it keeps the id stable
/// even if the namespace or type is renamed.
/// </para>
/// </summary>
[AttributeUsage(AttributeTargets.Interface | AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class ExtensionPointIdAttribute(string id) : Attribute
{
    public string Id { get; } = id;
}

/// <summary>
/// How many contributions a point accepts at the same time.
/// <para>
/// <see cref="Many"/> is the default: a point collects implementations and adding one never fails.
/// <see cref="Single"/> describes a capability slot: at most one live contribution, and a second
/// provider is a deployment error reported at registration time rather than a read-time surprise.
/// </para>
/// </summary>
public enum ExtensionPointCardinality
{
    /// <summary>Collects contributions; a second contributor is normal.</summary>
    Many = 0,

    /// <summary>Holds one contribution at a time; a second live contributor is rejected.</summary>
    Single = 1
}

/// <summary>Derives extension point ids from contract types.</summary>
public static class ExtensionPointIdentity
{
    /// <summary>
    /// Returns the id declared by <see cref="ExtensionPointIdAttribute"/>, or the type's full name,
    /// with an optional key suffix.
    /// </summary>
    public static string For<T>(string? key = null) => For(typeof(T), key);

    public static string For(Type contractType, string? key = null)
    {
        ArgumentNullException.ThrowIfNull(contractType);

        var declared = contractType.GetCustomAttribute<ExtensionPointIdAttribute>(inherit: false);
        var id = declared?.Id is { Length: > 0 } declaredId
            ? declaredId
            : contractType.FullName ?? contractType.Name;

        if (key is null)
            return id;

        if (string.IsNullOrWhiteSpace(key))
            throw new ArgumentException("An extension point key cannot be empty.", nameof(key));

        return $"{id}#{key.Trim()}";
    }
}


/// <summary>
/// A single contribution together with the plugin that registered it. The owner is recorded by the
/// registry at <c>Contribute</c> time, so a contributed value cannot claim a different identity.
/// </summary>
public sealed class ExtensionContribution<T>(T value, string ownerPluginId)
{
    public T Value { get; } = value;

    /// <summary>Id of the plugin that registered this contribution.</summary>
    public string OwnerPluginId { get; } = ownerPluginId;
}

/// <summary>
/// A named slot shared by all plugins. Contributions are tagged with their owner plugin so the
/// owning context can remove them on unload; the point itself is owned by whoever defined it.
/// </summary>
public sealed class ExtensionPoint<T> : IExtensionPoint
{
    private readonly List<ExtensionContribution<T>> _contributions = [];
    private readonly Lock _gate = new();

    internal ExtensionPoint(
        string id,
        string? displayName,
        string? ownerPluginId,
        ExtensionPointCardinality cardinality)
    {
        Id = id;
        DisplayName = displayName;
        OwnerPluginId = ownerPluginId;
        Cardinality = cardinality;
    }

    public string Id { get; }

    public string? DisplayName { get; }

    public string? OwnerPluginId { get; }

    public ExtensionPointCardinality Cardinality { get; }

    public Type ContributionType => typeof(T);

    /// <summary>Raised after a contribution is added.</summary>
    public event Action<ExtensionContribution<T>>? Added;

    /// <summary>Raised after a contribution is removed.</summary>
    public event Action<ExtensionContribution<T>>? Removed;

    /// <summary>Contributed values in registration order.</summary>
    public IReadOnlyList<T> Items
    {
        get
        {
            lock (_gate)
            {
                return [.. _contributions.Select(item => item.Value)];
            }
        }
    }

    /// <summary>
    /// Contributions in registration order, each tagged with the plugin that registered it. Use
    /// this instead of adding an identity member to the contract.
    /// </summary>
    public IReadOnlyList<ExtensionContribution<T>> Contributions
    {
        get
        {
            lock (_gate)
            {
                return [.. _contributions];
            }
        }
    }

    IReadOnlyList<object> IExtensionPoint.Items
    {
        get
        {
            lock (_gate)
            {
                return [.. _contributions.Select(item => (object)item.Value!)];
            }
        }
    }

    object? IExtensionPoint.SingleItem => GetSingle();

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _contributions.Count;
            }
        }
    }

    /// <summary>
    /// Returns the only contribution, or <c>null</c> when the point has none. Reading a point that
    /// really holds several contributions fails: returning "the first one" would hide a second
    /// implementer and make the result depend on activation order.
    /// </summary>
    public T? GetSingle()
    {
        lock (_gate)
        {
            if (_contributions.Count == 0)
                return default;

            if (_contributions.Count == 1)
                return _contributions[0].Value;

            throw new InvalidOperationException(
                $"Extension point '{Id}' holds {_contributions.Count} contributions " +
                $"({string.Join(", ", _contributions.Select(item => item.OwnerPluginId))}); " +
                "read it as a collection instead of a single value.");
        }
    }

    /// <summary>
    /// Adds a contribution. If a subscriber throws, the contribution is rolled back before the
    /// exception escapes, so a failed notification cannot leave a live item without an owner handle.
    /// </summary>
    internal IDisposable Add(T value, string ownerPluginId)
    {
        lock (_gate)
        {
            if (Cardinality == ExtensionPointCardinality.Single && _contributions.Count > 0)
            {
                throw new InvalidOperationException(
                    $"Extension point '{Id}' accepts a single contribution and already holds one " +
                    $"from '{_contributions[0].OwnerPluginId}'.");
            }

            var contribution = new ExtensionContribution<T>(value, ownerPluginId);
            _contributions.Add(contribution);

            try
            {
                Added?.Invoke(contribution);
            }
            catch
            {
                _contributions.Remove(contribution);
                throw;
            }

            return new Handle(this, contribution);
        }
    }

    private void Remove(ExtensionContribution<T> contribution)
    {
        lock (_gate)
        {
            if (!_contributions.Remove(contribution))
                return;

            Removed?.Invoke(contribution);
        }
    }

    private sealed class Handle(ExtensionPoint<T> point, ExtensionContribution<T> contribution) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            point.Remove(contribution);
        }
    }
}

/// <summary>
/// Non-generic view of an extension point, for host diagnostics and UI that must not reference the
/// plugin-published contract assembly.
/// </summary>
public interface IExtensionPoint
{
    string Id { get; }

    string? DisplayName { get; }

    string? OwnerPluginId { get; }

    Type ContributionType { get; }

    ExtensionPointCardinality Cardinality { get; }

    int Count { get; }

    /// <summary>Contributions as objects; boxed when the contract is a value type.</summary>
    IReadOnlyList<object> Items { get; }

    /// <summary>
    /// The only contribution as an object, or null when the point is empty. Fails when the point
    /// really holds several contributions, so host code that must not reference the contract still
    /// cannot silently pick one.
    /// </summary>
    object? SingleItem { get; }
}

/// <summary>Convenience helpers for extension point subscriptions.</summary>
public static class ExtensionPointExtensions
{
    /// <summary>
    /// Subscribes to a point. Track the returned handle on the plugin context so the subscription
    /// ends with the plugin.
    /// </summary>
    public static IDisposable Subscribe<T>(
        this ExtensionPoint<T> point,
        Action<ExtensionContribution<T>> added,
        Action<ExtensionContribution<T>>? removed = null)
    {
        ArgumentNullException.ThrowIfNull(point);
        ArgumentNullException.ThrowIfNull(added);

        point.Added += added;
        if (removed is not null)
            point.Removed += removed;

        return new Subscription(() =>
        {
            point.Added -= added;
            if (removed is not null)
                point.Removed -= removed;
        });
    }

    private sealed class Subscription(Action undo) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            undo();
        }
    }
}

