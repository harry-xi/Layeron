namespace Layeron.Plugin.Experimental;

/// <summary>One candidate that could not be loaded, with a human-readable reason.</summary>
public sealed record PluginFailure(string PluginId, string Reason);

/// <summary>Outcome of a <see cref="PluginManager.LoadAll"/> call.</summary>
public sealed class LoadReport
{
    internal LoadReport(IReadOnlyList<string> loaded, IReadOnlyList<PluginFailure> failed)
    {
        Loaded = loaded;
        Failed = failed;
    }

    /// <summary>Ids activated by this call, in activation order.</summary>
    public IReadOnlyList<string> Loaded { get; }

    /// <summary>Candidates that were not activated, including dependents of failed plugins.</summary>
    public IReadOnlyList<PluginFailure> Failed { get; }

    public bool Success => Failed.Count == 0;
}

/// <summary>
/// Outcome of <see cref="PluginManager.ReloadChangedContracts"/>.
/// <para>
/// A contract update is not an independent event: a contract exists because a plugin publishes it,
/// so applying a change means reloading that publisher's subtree.
/// </para>
/// </summary>
public sealed class ContractUpdateReport
{
    internal ContractUpdateReport(
        IReadOnlyList<string> changedContracts,
        IReadOnlyList<string> reloadedPlugins,
        IReadOnlyList<string> rootContractsChanged,
        IReadOnlyList<string> unpublishedContracts,
        IReadOnlyList<PluginFailure> failures)
    {
        ChangedContracts = changedContracts;
        ReloadedPlugins = reloadedPlugins;
        RootContractsChanged = rootContractsChanged;
        UnpublishedContracts = unpublishedContracts;
        Failures = failures;
    }

    /// <summary>Contract simple names whose on-disk identity changed.</summary>
    public IReadOnlyList<string> ChangedContracts { get; }

    /// <summary>Ids of the reloadable publishers whose subtree was rebuilt.</summary>
    public IReadOnlyList<string> ReloadedPlugins { get; }

    /// <summary>
    /// Contracts that changed but belong to the frozen root. They are reported for diagnostics only:
    /// there is no update operation for a root contract, so this is never an attempted-and-refused
    /// action, only the statement that the host must be restarted.
    /// </summary>
    public IReadOnlyList<string> RootContractsChanged { get; }

    /// <summary>Deployed contracts nobody publishes; the host cannot attribute them to a subtree.</summary>
    public IReadOnlyList<string> UnpublishedContracts { get; }

    /// <summary>Plugins that failed to come back after their publisher was rebuilt.</summary>
    public IReadOnlyList<PluginFailure> Failures { get; }

    public bool Changed => ChangedContracts.Count > 0;

    public bool Success => Failures.Count == 0;
}

/// <summary>
/// A read-only view of one live contract context. There is one per publishing plugin, mirroring the
/// dependency graph rather than a flattened group.
/// </summary>
public sealed record ContractContextInfo(
    string OwnerPluginId,
    IReadOnlyList<string> Contracts,
    bool IsRoot);
