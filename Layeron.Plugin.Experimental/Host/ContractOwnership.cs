namespace Layeron.Plugin.Experimental;

/// <summary>
/// Who publishes which contract, and whether the reference graph around it is sound.
/// <para>
/// A contract always has exactly one owner plugin. That single fact replaces the equivalence-class
/// grouping the host used before: ownership is a forest over contracts, and a consumer reaches its
/// contract's owner by walking the dependency graph. Two plugins that never depend on each other are
/// therefore guaranteed to observe different contract instances only if they also cannot reach the
/// same owner - and that would already be a broken reference.
/// </para>
/// </summary>
internal sealed class ContractOwnership
{
    private readonly Dictionary<string, string> _owners;

    private ContractOwnership(Dictionary<string, string> owners, IReadOnlyList<PluginFailure> failures)
    {
        _owners = owners;
        Failures = failures;
    }

    public IReadOnlyList<PluginFailure> Failures { get; }

    public IReadOnlyDictionary<string, string> Owners => _owners;

    public string? OwnerOf(string contract) => _owners.GetValueOrDefault(contract);

    public static ContractOwnership Plan(
        IReadOnlyCollection<PluginDescriptor> descriptors,
        ContractCatalog catalog,
        IReadOnlyDictionary<string, IReadOnlyList<string>> references)
    {
        var failures = new List<PluginFailure>();
        var owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var byId = descriptors.ToDictionary(descriptor => descriptor.Id, StringComparer.Ordinal);

        foreach (var descriptor in descriptors)
        {
            foreach (var contract in descriptor.Contracts)
            {
                if (owners.TryGetValue(contract, out var existing))
                {
                    if (!string.Equals(existing, descriptor.Id, StringComparison.Ordinal))
                    {
                        failures.Add(new PluginFailure(
                            descriptor.Id,
                            $"Contract '{contract}' is also declared by plugin '{existing}'."));
                    }

                    continue;
                }

                owners[contract] = descriptor.Id;
            }
        }

        foreach (var descriptor in descriptors)
        {
            if (!references.TryGetValue(descriptor.Id, out var referenced))
                continue;

            var ancestors = AncestorPlugins(descriptor.Id, byId);

            foreach (var contract in referenced)
            {
                if (!catalog.Contains(contract))
                    continue;

                if (!owners.TryGetValue(contract, out var owner))
                {
                    failures.Add(new PluginFailure(
                        descriptor.Id,
                        $"Plugin '{descriptor.Id}' references deployed contract '{contract}', but no " +
                        "known plugin publishes it, so the host cannot tell who owns its type identity."));
                    continue;
                }

                if (string.Equals(owner, descriptor.Id, StringComparison.Ordinal))
                    continue;

                // An application plugin lives as long as the host, so the contract it resolves can
                // never be replaced. A reloadable publisher would make that impossible to honour.
                if (descriptor.Lifetime == PluginLifetime.Application &&
                    byId[owner].Lifetime != PluginLifetime.Application)
                {
                    failures.Add(new PluginFailure(
                        descriptor.Id,
                        $"Application-lifetime plugin '{descriptor.Id}' references contract " +
                        $"'{contract}', which is published by reloadable plugin '{owner}'. " +
                        "An application plugin must not depend on a contract that can be hot updated."));
                    continue;
                }

                // The consumer must be able to reach the publisher through declared dependencies.
                // Otherwise it would resolve from nowhere and silently get a private copy, and a
                // publisher unload would leave it on a stale type.
                if (!ancestors.Contains(owner, StringComparer.Ordinal))
                {
                    failures.Add(new PluginFailure(
                        descriptor.Id,
                        $"Plugin '{descriptor.Id}' references contract '{contract}' published by " +
                        $"'{owner}' but does not depend on '{owner}', directly or transitively. " +
                        "Declare the dependency so the consumer reloads with the publisher."));
                }
            }
        }

        return new ContractOwnership(owners, failures);
    }

    /// <summary>
    /// Every plugin reachable from <paramref name="pluginId"/> by following declared dependencies,
    /// dependency-first. This is the set of plugins whose contract contexts the plugin resolves
    /// through, and it is why reload granularity is a subtree rather than a whole component.
    /// </summary>
    public static IReadOnlyList<string> AncestorPlugins(
        string pluginId,
        IReadOnlyDictionary<string, PluginDescriptor> byId)
    {
        var ordered = new List<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal) { pluginId };

        Visit(pluginId);
        return ordered;

        void Visit(string id)
        {
            if (!byId.TryGetValue(id, out var descriptor))
                return;

            foreach (var dependency in descriptor.Dependencies
                         .Select(item => item.Id)
                         .OrderBy(item => item, StringComparer.Ordinal))
            {
                if (!visited.Add(dependency))
                    continue;

                Visit(dependency);
                ordered.Add(dependency);
            }
        }
    }
}
