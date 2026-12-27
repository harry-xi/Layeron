namespace Layeron.Contracts;

/// <summary>
/// Naming conventions for the keybinding settings section, extension points and stable binding ids.
/// Host ids use <c>layeron.</c>; plugin ids are scoped as <c>plugin.&lt;pluginId&gt;.&lt;localId&gt;</c>.
/// </summary>
public static class InputKeys
{
    /// <summary>Settings section holding user overrides for commands and interactions.</summary>
    public const string Section = "app.keybindings";

    public const string CommandsPoint = "layeron.commands";

    public const string InteractionsPoint = "layeron.interactions";

    public const string HostIdPrefix = "layeron.";

    /// <summary>
    /// Scopes a plugin-local id into <c>plugin.&lt;pluginId&gt;.&lt;localId&gt;</c>. Ids already scoped to
    /// the same plugin are returned unchanged; host ids and ids claiming another plugin are rejected.
    /// </summary>
    public static string ScopePluginId(string pluginId, string localId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentException.ThrowIfNullOrWhiteSpace(localId);

        var trimmed = localId.Trim();
        var ownerPrefix = SettingsKeys.PluginOwnerPrefix(pluginId);
        if (trimmed.StartsWith(ownerPrefix, StringComparison.Ordinal))
            return trimmed;

        if (trimmed.StartsWith(SettingsKeys.PluginPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Binding id '{localId}' claims another plugin owner; pass a plugin-local id instead.");
        }

        if (trimmed.StartsWith(HostIdPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Binding id '{localId}' uses the host prefix '{HostIdPrefix}'; pass a plugin-local id instead.");
        }

        return SettingsKeys.Plugin(pluginId, trimmed);
    }

    public static string PluginOwnerPrefix(string pluginId) => SettingsKeys.PluginOwnerPrefix(pluginId);
}
