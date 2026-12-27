namespace Layeron.Contracts;

/// <summary>The value shape used by a generated settings field.</summary>
public enum SettingFieldKind
{
    Boolean,
    Integer,
    Number,
    Text,
    Enum,
    Color,
}

/// <summary>One option of an enum-backed field.</summary>
public sealed record SettingOptionDescriptor(
    object Value,
    string Label,
    string? SwatchLightHex = null,
    string? SwatchDarkHex = null);

/// <summary>Pure-data description of one generated setting field.</summary>
public sealed record SettingFieldDescriptor(
    string PropertyName,
    string Title,
    string? Description,
    string? Group,
    string? Unit,
    SettingFieldKind Kind,
    SettingControl Control,
    Type ValueType,
    IReadOnlyList<SettingOptionDescriptor> Options,
    double? Minimum,
    double? Maximum,
    double? Step,
    string? Format,
    string? Placeholder,
    bool IsSecret);

/// <summary>A group of fields shown under an optional heading.</summary>
public sealed record SettingGroupDescriptor(string? Title, IReadOnlyList<SettingFieldDescriptor> Fields);

/// <summary>Pure-data description of a generated settings page.</summary>
public sealed record SettingsPageDescriptor(
    string Id,
    string Title,
    string? Description,
    string Category,
    int Order,
    IReadOnlyList<SettingGroupDescriptor> Groups);

/// <summary>
/// A generated page contribution: the section handle plus the descriptor the host renderer needs.
/// The section handle is owned by the plugin registration and is released when the page is removed.
/// </summary>
public sealed record GeneratedSettingsPage(ISettingsSection Section, SettingsPageDescriptor Descriptor);

/// <summary>Naming conventions for settings sections and the settings page extension point.</summary>
public static class SettingsKeys
{
    public const string HostPrefix = "app.";

    public const string PluginPrefix = "plugin.";

    public const string SettingsPagesPoint = "layeron.settings.pages";

    public static string Host(string localId) => HostPrefix + ValidateLocal(localId);

    public static string Plugin(string pluginId, string localId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        return PluginPrefix + pluginId + "." + ValidateLocal(localId);
    }

    public static string PluginOwnerPrefix(string pluginId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        return PluginPrefix + pluginId + ".";
    }

    private static string ValidateLocal(string localId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localId);
        return localId.Trim();
    }
}
