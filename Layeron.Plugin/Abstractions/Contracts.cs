namespace Layeron.Plugin;

/// <summary>
/// How long a plugin is allowed to live.
/// <para>
/// A <see cref="Reloadable"/> plugin may be unloaded or hot reloaded at any time. An
/// <see cref="Application"/> plugin is part of the host's own lifetime: it is loaded once during
/// startup and can only be torn down by <see cref="PluginManager.Shutdown"/>.
/// </para>
/// </summary>
public enum PluginLifetime
{
    /// <summary>Can be unloaded and loaded again while the host keeps running.</summary>
    Reloadable = 0,

    /// <summary>Lives until the host shuts down; hot reload is deliberately not supported.</summary>
    Application = 1
}

/// <summary>
/// A dependency on another plugin. <paramref name="MinimumVersion"/> is optional and is compared
/// with <see cref="PluginDescriptor.Version"/> using <see cref="Version"/> semantics.
/// <para>
/// <paramref name="Optional"/> changes only what a <em>missing</em> provider means. Once the
/// provider is loaded the dependency is indistinguishable from a required one: it orders
/// activation, enforces the minimum version and participates in cascade unload and reload. That
/// keeps the "no plugin ever observes a stale dependency instance" invariant intact; an optional
/// dependency is a probe, not a weaker edge.
/// </para>
/// </summary>
public sealed record PluginDependency(
    string Id,
    string? MinimumVersion = null,
    bool Optional = false)
{
    public override string ToString() =>
        $"{(Optional ? "?" : string.Empty)}{(MinimumVersion is null ? Id : $"{Id}@{MinimumVersion}")}";
}

/// <summary>
/// Everything the host needs to know about a plugin before running it.
/// <para>
/// A descriptor describes either an in-process plugin (<see cref="Factory"/>) or an assembly-backed
/// plugin (<see cref="AssemblyPath"/>). Dependencies live here rather than in the plugin instance,
/// because the host must be able to order plugins before executing any of their code.
/// </para>
/// <para>
/// The same type is also the public description after loading. Identity fields are non-null and
/// either required or defaulted, so host-discovered plugins and a loader's children are described
/// alike without null checks at call sites. There is deliberately no second "loaded plugin info"
/// type.
/// </para>
/// </summary>
public sealed record PluginDescriptor
{
    /// <summary>The pseudo-source id used for host discovery.</summary>
    public const string HostSourceId = "host";

    /// <summary>Stable, unique plugin id.</summary>
    public required string Id { get; init; }

    /// <summary>Display name. Required; use the id when a plugin has no separate name.</summary>
    public required string Name { get; init; }

    /// <summary>Plugin version, compared with <see cref="System.Version"/> semantics.</summary>
    public required string Version { get; init; }

    /// <summary>Optional prose; empty when the plugin does not provide one.</summary>
    public string Description { get; init; } = string.Empty;

    /// <summary>Plugin API version the plugin was built against. Required; never assumed.</summary>
    public required string ApiVersion { get; init; }

    public PluginLifetime Lifetime { get; init; } = PluginLifetime.Reloadable;

    /// <summary>Plugins that must be loaded before this one may be activated.</summary>
    public IReadOnlyList<PluginDependency> Dependencies { get; init; } = [];

    /// <summary>
    /// Simple names of the contract assemblies this plugin publishes into the shared contract
    /// directory. A contract is always plugin-contributed: the host only needs to know which plugin
    /// owns it so it can decide whether the contract is fixed (its owner is application-lifetime) or
    /// updatable (its owner can be hot reloaded).
    /// </summary>
    public IReadOnlyList<string> Contracts { get; init; } = [];

    /// <summary>Assembly to load in a collectible load context, for assembly-backed plugins.</summary>
    public string? AssemblyPath { get; init; }

    /// <summary>
    /// Creates the plugin instance. Called once per activation, so a reload gets a fresh instance.
    /// Set this instead of <see cref="AssemblyPath"/> for an in-process plugin.
    /// <para>
    /// The factory receives the activation context and must pass that same instance to the
    /// plugin's constructor. It must return a fresh plugin each time: a cached instance would keep
    /// the context of an earlier activation.
    /// </para>
    /// </summary>
    public Func<IPluginContext, IPlugin>? Factory { get; init; }

    /// <summary>
    /// The source that discovered this plugin, or <see cref="HostSourceId"/>. The manager writes it
    /// when the descriptor enters the candidate set; a source cannot claim another source's id.
    /// </summary>
    public string SourceId { get; init; } = HostSourceId;

    /// <summary>True when a loader's source discovered this plugin.</summary>
    public bool FromLoader => !string.Equals(SourceId, HostSourceId, StringComparison.Ordinal);

    /// <summary>
    /// Normalizes fields a source may legitimately omit and stamps the real discovery source.
    /// A source never reads assembly metadata, so without this its children would look poorer than
    /// host-discovered plugins even though the host describes both the same way.
    /// </summary>
    internal PluginDescriptor WithDefaults(string? sourceId) => this with
    {
        Name = string.IsNullOrWhiteSpace(Name) ? Id : Name,
        SourceId = sourceId ?? HostSourceId
    };
}

/// <summary>
/// A unit of host functionality.
/// <para>
/// The activation context is a constructor dependency. An instance therefore never exists without
/// its scope, so a plugin that needs the context outside <see cref="Activate"/> can keep it in a
/// readonly field instead of assigning a placeholder later during activation.
/// </para>
/// <para>
/// Constructors should still only capture the context and initialize state. Registration belongs in
/// <see cref="Activate"/> (or <see cref="IApplicationPlugin.OnLoad"/>), and a constructor must not
/// let <c>this</c> escape to an external owner: the object is not fully constructed yet. The host
/// cannot enforce that rule, but it does treat construction as part of the activation transaction:
/// if a constructor throws, the context is disposed and everything it registered is rolled back.
/// </para>
/// </summary>
public interface IPlugin
{
    /// <summary>
    /// Called once after the plugin's dependencies are loaded. Everything a plugin registers through
    /// the constructor-supplied context is removed automatically when that context is disposed, so
    /// there is no shutdown method to forget.
    /// </summary>
    void Activate();
}

/// <summary>
/// A plugin that participates in host startup and shutdown.
/// <para>
/// Call order is fixed: every application plugin's <see cref="OnLoad"/>, then its
/// <see cref="IPlugin.Activate"/>, then - after all application plugins are loaded -
/// <see cref="OnEnable"/>. Only then are reloadable plugins activated. At shutdown, reloadable
/// plugins are disposed first, then <see cref="OnHostShutdown"/> runs in reverse dependency order.
/// </para>
/// <para>
/// Every callback uses the same context instance that was passed to the constructor; no callback
/// receives a second one.
/// </para>
/// </summary>
public interface IApplicationPlugin : IPlugin
{
    /// <summary>Load-time work, run before any regular plugin is activated.</summary>
    void OnLoad();

    /// <summary>Enables the plugin after all application plugins have been loaded.</summary>
    void OnEnable();

    /// <summary>Last callback before the host tears the plugin down.</summary>
    void OnHostShutdown();
}

/// <summary>The plugin's lifetime-scoped entry point. The host disposes it; plugins do not.</summary>
public interface IPluginContext : IDisposable
{
    string PluginId { get; }

    PluginDescriptor Descriptor { get; }

    /// <summary>Host-provided diagnostic log; the only non-contract capability passed to every plugin.</summary>
    IPluginLog Log { get; }

    IPluginRegistry Registry { get; }

    /// <summary>Folder containing the plugin assembly, when it was loaded from an assembly.</summary>
    string? PluginDirectory { get; }

    /// <summary>
    /// Describes a declared dependency if it is currently loaded, or null otherwise. Works for both
    /// required and optional dependencies; it is the supported way to probe an optional one without
    /// inventing a second shared contract type.
    /// </summary>
    PluginDescriptor? GetDependency(string pluginId);

    bool IsDisposed { get; }
}

/// <summary>
/// The contribution surface. Every registration is owned by the calling context and is undone when
/// that context is disposed, so unload is a single reverse-order replay.
/// </summary>
public interface IPluginRegistry
{
    /// <summary>
    /// Defines a shared extension point. The point id comes from <typeparamref name="T"/> (its
    /// <see cref="ExtensionPointIdAttribute"/> or full name), so call sites do not repeat a string.
    /// Defining the same contract twice returns the same point.
    /// </summary>
    /// <param name="key">
    /// Optional discriminator for the uncommon case where one contract needs several independent
    /// points. The common case leaves it null.
    /// </param>
    /// <param name="displayName">Optional human-readable name.</param>
    /// <param name="cardinality">
    /// Whether the point collects contributions or holds one. A single-slot point rejects a second
    /// live contribution at registration time.
    /// </param>
    /// <remarks>
    /// A point may only be defined by the plugin that publishes <typeparamref name="T"/>'s contract
    /// assembly, so the point's lifetime always follows the contract's type identity. A consumer that
    /// needs the point must wait for the publisher instead of creating it.
    /// </remarks>
    ExtensionPoint<T> DefinePoint<T>(
        string? key = null,
        string? displayName = null,
        ExtensionPointCardinality cardinality = ExtensionPointCardinality.Many);

    /// <summary>Looks up the point for a contract, optionally selecting one keyed variant.</summary>
    ExtensionPoint<T>? GetPoint<T>(string? key = null);

    /// <summary>
    /// Contributes a value to the point for <typeparamref name="T"/>; the contribution disappears
    /// with this plugin.
    /// <para>
    /// If the point does not exist yet, it is created implicitly - but only by the plugin that
    /// publishes <typeparamref name="T"/>'s contract, so the point is still owned by its publisher
    /// and is destroyed with it. A consumer calling this before the publisher has defined the point
    /// fails with an explicit message rather than owning a point that its own unload would remove.
    /// </para>
    /// </summary>
    IDisposable Contribute<T>(T value, string? key = null);

    /// <summary>
    /// Contributes the single implementation of <typeparamref name="T"/>, creating a
    /// <see cref="ExtensionPointCardinality.Single"/> point implicitly when needed. A second live
    /// provider fails the registration; it is never resolved by picking one of the two.
    /// </summary>
    IDisposable Provide<T>(T value, string? key = null) where T : class;

    /// <summary>
    /// Returns the single contribution of <typeparamref name="T"/>, or null when the point is absent
    /// or empty. A point that holds several contributions fails, so this is only safe for contracts
    /// whose point is a capability slot.
    /// </summary>
    T? TryGet<T>(string? key = null) where T : class;

    /// <summary>Returns the single contribution of <typeparamref name="T"/> or throws when absent.</summary>
    T Require<T>(string? key = null) where T : class;

    /// <summary>Attaches an arbitrary disposable to the plugin's lifetime.</summary>
    IDisposable Track(IDisposable disposable);

    /// <summary>
    /// Registers a source: this plugin becomes a loader, and everything the source discovers is
    /// activated as a child of this plugin. Only application-lifetime plugins may call this.
    /// </summary>
    IDisposable AddPluginSource(IPluginSource source);

    IReadOnlyCollection<string> PointIds { get; }
}

/// <summary>Minimal plugin-facing log.</summary>
public interface IPluginLog
{
    void Debug(string message);

    void Info(string message);

    void Warn(string message);

    void Error(string message, Exception? exception = null);
}

/// <summary>Version of the plugin contract implemented by this experimental system.</summary>
public static class PluginApi
{
    public const string Version = "1.0";

    /// <summary>
    /// Compares the numeric major versions of a declared plugin API and the host API. Invalid or
    /// unparseable declarations are incompatible instead of accidentally matching by string prefix.
    /// </summary>
    internal static bool IsCompatible(string declaredVersion, string hostVersion = Version)
    {
        return TryGetMajor(declaredVersion, out var declared) &&
               TryGetMajor(hostVersion, out var current) &&
               declared == current;
    }

    private static bool TryGetMajor(string declared, out int major)
    {
        major = 0;
        if (string.IsNullOrWhiteSpace(declared))
            return false;

        var trimmed = declared.Trim();
        if (System.Version.TryParse(trimmed, out var parsed))
        {
            major = parsed.Major;
            return true;
        }

        var first = trimmed.Split('.')[0];
        return int.TryParse(first, out major);
    }
}

/// <summary>Assembly-level metadata keys used for discovery without executing plugin code.</summary>
public static class PluginMetadataKeys
{
    public const string Id = "LayeronPluginId";
    public const string Name = "LayeronPluginName";
    public const string Version = "LayeronPluginVersion";
    public const string Description = "LayeronPluginDescription";
    public const string ApiVersion = "LayeronPluginApiVersion";
    public const string Lifetime = "LayeronPluginLifetime";
    public const string Dependencies = "LayeronPluginDependencies";

    /// <summary>
    /// Semicolon-separated simple names of contract assemblies this plugin publishes into the shared
    /// contract directory. A contract exists because a plugin publishes it; declaring the owner here
    /// is what lets the host tie a contract's mutability to its owner's lifetime.
    /// </summary>
    public const string Contracts = "LayeronPluginContracts";
}

/// <summary>Marks the single entry class of an assembly-backed plugin.</summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class PluginAttribute(string id) : Attribute
{
    public string Id { get; } = id;
}

