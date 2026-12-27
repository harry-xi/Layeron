using System.Reflection;
using System.Runtime.Loader;

namespace Layeron.Plugin;

/// <summary>
/// One collectible load context per assembly-backed plugin.
/// <para>
/// Resolution follows the dependency graph rather than a flattened group:
/// </para>
/// <list type="number">
/// <item>Contracts this plugin publishes itself.</item>
/// <item>Contracts of its ancestors, walked dependency-first. The publisher's context owns the
/// assembly, so every consumer on the path binds to one <c>Type</c>.</item>
/// <item>Assemblies the host process already carries resolve from the default context; deferring
/// keeps <see cref="IPlugin"/> a single type.</item>
/// <item>Everything else is a private dependency of this plugin and comes from its own folder.</item>
/// </list>
/// <para>
/// Because a plugin never loads a contract for a dependency of its own, reloading a plugin only
/// replaces the contexts in its own subtree. Its ancestors keep their contract identities, which is
/// the reload granularity the dependency tree already implies.
/// </para>
/// </summary>
internal sealed class PluginLoadContext : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver _resolver;
    private readonly IReadOnlyList<ContractContext> _contracts;
    private readonly string _assemblyPath;

    /// <param name="contracts">
    /// Contract contexts in resolution order: the plugin's own context (when it publishes
    /// something), then its ancestors dependency-first.
    /// </param>
    public PluginLoadContext(
        string ownerPluginId,
        string assemblyPath,
        IReadOnlyList<ContractContext> contracts)
        : base($"LayeronPlugin:{Path.GetFileNameWithoutExtension(assemblyPath)}", isCollectible: true)
    {
        OwnerPluginId = ownerPluginId;
        _resolver = new AssemblyDependencyResolver(assemblyPath);
        _contracts = contracts;
        _assemblyPath = Path.GetFullPath(assemblyPath);
    }

    /// <summary>
    /// The plugin this context belongs to. Contract types carried by the plugin itself are attributed
    /// to it, which is how the point registry knows the contract has no other publisher.
    /// </summary>
    public string OwnerPluginId { get; }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (assemblyName.Name is not { } name)
            return null;

        // Contracts first: a stray private copy in the plugin folder must not win.
        foreach (var contracts in _contracts)
        {
            if (contracts.TryLoad(assemblyName) is { } contract)
                return contract;
        }

        if (Default.Assemblies.Any(assembly =>
                string.Equals(assembly.GetName().Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        // Host-carried assemblies do not need to have been touched yet: if one is deployed next to
        // the host executable, resolve that copy into the default context even when it is not loaded
        // yet. Otherwise a private copy in the plugin folder would create a second type identity.
        if (TryResolveHostCarried(name, out var hostAssembly))
            return hostAssembly;

        var path = _resolver.ResolveAssemblyToPath(assemblyName);
        return path is null ? null : LoadFromAssemblyPath(path);
    }

    private bool TryResolveHostCarried(string name, out Assembly? assembly)
    {
        assembly = null;

        var hostPath = Path.Combine(AppContext.BaseDirectory, $"{name}.dll");
        if (!File.Exists(hostPath))
            return false;

        // Never pull the plugin's own entry assembly into the default context, even if it happens
        // to be deployed directly next to the host executable.
        if (string.Equals(Path.GetFullPath(hostPath), _assemblyPath, StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            assembly = Default.LoadFromAssemblyPath(hostPath);
            return true;
        }
        catch (Exception ex) when (ex is FileLoadException or BadImageFormatException)
        {
            // Another thread loaded the host assembly first, or the file is not a managed assembly;
            // fall back to normal resolution instead of breaking plugin loading.
            return false;
        }
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        var path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        return path is null ? IntPtr.Zero : LoadUnmanagedDllFromPath(path);
    }
}
