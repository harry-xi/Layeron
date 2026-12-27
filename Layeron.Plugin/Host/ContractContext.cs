using System.Reflection;
using System.Runtime.Loader;

namespace Layeron.Plugin;

/// <summary>
/// The contract assemblies one plugin resolves, loaded in a context owned by that plugin.
/// <para>
/// There are exactly two kinds, and they are different types rather than one type with a flag:
/// </para>
/// <list type="bullet">
/// <item><see cref="RootContractContext"/> - published by an application-lifetime plugin. It is not
/// collectible and there is no operation that replaces it, so "update the root" is not a rejected
/// request; it cannot be expressed.</item>
/// <item><see cref="PluginContractContext"/> - published by a reloadable plugin. It is collectible and
/// is dropped with its publisher's subtree, so the next activation reads the deployment again.</item>
/// </list>
/// </summary>
internal abstract class ContractContext : AssemblyLoadContext
{
    private readonly Dictionary<string, string> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly IReadOnlyList<ContractContext> _ancestors;

    protected ContractContext(
        string ownerPluginId,
        IEnumerable<KeyValuePair<string, string>> contracts,
        IReadOnlyList<ContractContext> ancestors,
        bool collectible,
        Action<string>? warn)
        : base($"LayeronPluginContracts:{ownerPluginId}", isCollectible: collectible)
    {
        OwnerPluginId = ownerPluginId;
        _ancestors = ancestors;

        foreach (var (name, path) in contracts)
        {
            // Host-carried assemblies always come from the default context. A second copy here
            // would be exactly the type-identity split this context exists to prevent. This also
            // covers host assemblies that have not been touched yet when the contract context is
            // constructed.
            if (Default.Assemblies.Any(assembly =>
                    string.Equals(assembly.GetName().Name, name, StringComparison.OrdinalIgnoreCase)) ||
                File.Exists(Path.Combine(AppContext.BaseDirectory, $"{name}.dll")))
            {
                warn?.Invoke($"Ignoring host-carried assembly '{name}' in the shared contract directory.");
                continue;
            }

            if (!_files.TryAdd(name, path))
                warn?.Invoke($"Plugin '{ownerPluginId}' declares contract '{name}' twice.");
        }
    }

    public string OwnerPluginId { get; }

    public IReadOnlyCollection<string> Names => _files.Keys;

    public Assembly? TryLoad(AssemblyName assemblyName)
    {
        if (assemblyName.Name is not { } name)
            return null;

        if (_files.TryGetValue(name, out var path))
        {
            foreach (var loaded in Assemblies)
            {
                if (string.Equals(loaded.GetName().Name, name, StringComparison.OrdinalIgnoreCase))
                    return loaded;
            }

            return LoadFromAssemblyPath(path);
        }

        // A contract assembly may reference another contract published by an ancestor publisher.
        // Resolve through the ancestor chain dependency-first so that the type keeps a single
        // identity instead of falling through to the default context and failing.
        foreach (var ancestor in _ancestors)
        {
            if (ancestor.TryLoad(assemblyName) is { } inherited)
                return inherited;
        }

        return null;
    }

    protected override Assembly? Load(AssemblyName assemblyName) => TryLoad(assemblyName);
}

/// <summary>
/// A contract context published by an application-lifetime plugin.
/// <para>
/// This is the root of the contract tree: it is non-collectible, it outlives every consumer, and the
/// host never unloads or replaces it. A change to one of its assemblies requires restarting the host,
/// which is why no API accepts it as an update target.
/// </para>
/// </summary>
internal sealed class RootContractContext : ContractContext
{
    public RootContractContext(
        string ownerPluginId,
        IEnumerable<KeyValuePair<string, string>> contracts,
        IReadOnlyList<ContractContext> ancestors,
        Action<string>? warn)
        : base(ownerPluginId, contracts, ancestors, collectible: false, warn)
    {
    }
}

/// <summary>
/// A contract context published by a reloadable plugin. It belongs to that plugin's subtree: when the
/// publisher is unloaded the context is dropped, and the next activation reads the deployment again.
/// </summary>
internal sealed class PluginContractContext : ContractContext
{
    public PluginContractContext(
        string ownerPluginId,
        IEnumerable<KeyValuePair<string, string>> contracts,
        IReadOnlyList<ContractContext> ancestors,
        Action<string>? warn)
        : base(ownerPluginId, contracts, ancestors, collectible: true, warn)
    {
    }
}
