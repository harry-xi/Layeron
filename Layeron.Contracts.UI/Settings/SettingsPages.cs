using System.Reflection;
using Aprillz.MewUI.Controls;
using Layeron.Contracts;
using Layeron.Plugin;

namespace Layeron.Contracts.UI;

/// <summary>
/// A page contributed to the host settings window. Exactly one content source must be set:
/// either <see cref="ContentFactory"/> for a plugin-owned custom control, or <see cref="Generated"/>
/// for a page generated from a settings class.
/// </summary>
[ExtensionPointId(SettingsKeys.SettingsPagesPoint)]
public sealed record SettingsPageContribution
{
    /// <summary>
    /// Globally unique page id. Plugin helpers scope the local id as
    /// <c>plugin.&lt;pluginId&gt;.&lt;localId&gt;</c>.
    /// </summary>
    public required string Id { get; init; }

    public required string Title { get; init; }

    public string? Description { get; init; }

    public string? Category { get; init; }

    public int Order { get; init; } = 100;

    /// <summary>
    /// Creates the custom page content. Invoked lazily the first time the page is shown in a
    /// settings window session; the host owns the returned control and disposes it when the window
    /// closes or when the contribution is removed. A new window session creates a fresh instance.
    /// </summary>
    public Func<UIElement>? ContentFactory { get; init; }

    /// <summary>A generated page: section handle plus schema descriptor.</summary>
    public GeneratedSettingsPage? Generated { get; init; }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Id))
            throw new InvalidOperationException("A settings page must declare a non-empty Id.");
        if (string.IsNullOrWhiteSpace(Title))
            throw new InvalidOperationException($"Settings page '{Id}' must declare a non-empty Title.");
        if (ContentFactory is null == Generated is null)
        {
            throw new InvalidOperationException(
                $"Settings page '{Id}' must set exactly one of ContentFactory or Generated.");
        }

        if (Generated is not null &&
            !string.Equals(Generated.Section.Key, Id, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Settings page '{Id}' has a generated section bound to '{Generated.Section.Key}'; " +
                "the page id and section key must match.");
        }
    }
}

/// <summary>
/// Handle returned by the generated page helper. Disposing it removes the page and releases the
/// typed section; the plugin context tracks it automatically, so unload is deterministic.
/// </summary>
public sealed class SettingsPageRegistration<T> : IDisposable where T : class
{
    private IDisposable? _contribution;
    private ISettingsSection<T>? _section;
    private bool _disposed;

    internal SettingsPageRegistration(string pageId, ISettingsSection<T> section, IDisposable contribution)
    {
        PageId = pageId;
        _section = section;
        _contribution = contribution;
    }

    public string PageId { get; }

    public string SectionKey => PageId;

    public ISettingsSection<T> Section =>
        _section ?? throw new ObjectDisposedException(nameof(SettingsPageRegistration<T>));

    /// <summary>Removes the page first (so its content is disposed), then releases the section handle.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        var contribution = _contribution;
        _contribution = null;
        contribution?.Dispose();

        var section = _section;
        _section = null;
        section?.Dispose();
    }
}

/// <summary>Plugin-facing helpers for settings sections and settings pages.</summary>
public static class SettingsRegistryExtensions
{
    /// <summary>Contributes a custom page; <paramref name="page"/> uses a plugin-local id.</summary>
    public static IDisposable AddSettingsPage(this IPluginContext context, SettingsPageContribution page)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(page);
        page.Validate();

        var scopedId = ScopeId(context.PluginId, page.Id);
        var scoped = string.Equals(scopedId, page.Id, StringComparison.Ordinal)
            ? page
            : page with { Id = scopedId };

        // Contribute is tracked by the plugin context automatically; disposing the returned handle
        // early still removes the page immediately.
        return context.Registry.Contribute(scoped);
    }

    /// <summary>
    /// Contributes a page generated from <typeparamref name="T"/>'s attributes and public
    /// read/write properties. The section and page are both tracked by the plugin context; JSON
    /// values survive plugin reload even though the page and section handle are recreated.
    /// </summary>
    public static SettingsPageRegistration<T> AddSettingsPage<T>(
        this IPluginContext context,
        T? defaults = null,
        string? pageId = null,
        string? title = null,
        string? description = null,
        string? category = null,
        int? order = null) where T : class
    {
        ArgumentNullException.ThrowIfNull(context);

        var pageAttribute = typeof(T).GetCustomAttribute<SettingsPageAttribute>(inherit: false);
        var localId = pageId ?? pageAttribute?.Id;
        if (string.IsNullOrWhiteSpace(localId))
        {
            throw new InvalidOperationException(
                $"Settings type '{typeof(T).FullName}' needs [SettingsPage(id)] or an explicit pageId.");
        }

        var descriptor = SettingsSchema.Describe(
            typeof(T),
            id: localId,
            title: title,
            description: description,
            category: category,
            order: order);

        var scopedId = ScopeId(context.PluginId, localId);
        var settings = context.Registry.Require<ISettingsService>();
        var section = settings.GetSection<T>(scopedId, defaults);

        try
        {
            var contribution = new SettingsPageContribution
            {
                Id = scopedId,
                Title = descriptor.Title,
                Description = descriptor.Description,
                Category = descriptor.Category,
                Order = descriptor.Order,
                Generated = new GeneratedSettingsPage(section, descriptor),
            };
            contribution.Validate();

            var handle = context.Registry.Contribute(contribution);
            var registration = new SettingsPageRegistration<T>(scopedId, section, handle);

            try
            {
                context.Registry.Track(registration);
            }
            catch
            {
                registration.Dispose();
                throw;
            }

            return registration;
        }
        catch
        {
            section.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Opens a plugin-scoped settings section (keyed as <c>plugin.&lt;pluginId&gt;.&lt;localKey&gt;</c>)
    /// tracked by the plugin context.
    /// </summary>
    public static ISettingsSection<T> GetSettingsSection<T>(
        this IPluginContext context,
        string localKey,
        T? defaults = null) where T : class
    {
        ArgumentNullException.ThrowIfNull(context);
        var key = SettingsKeys.Plugin(context.PluginId, localKey);
        var settings = context.Registry.Require<ISettingsService>();
        var section = settings.GetSection<T>(key, defaults);
        try
        {
            context.Registry.Track(section);
            return section;
        }
        catch
        {
            section.Dispose();
            throw;
        }
    }

    private static string ScopeId(string pluginId, string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        var trimmed = id.Trim();
        var prefix = SettingsKeys.PluginOwnerPrefix(pluginId);
        if (trimmed.StartsWith(prefix, StringComparison.Ordinal))
            return trimmed;

        if (trimmed.StartsWith(SettingsKeys.PluginPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Settings page id '{id}' claims another plugin owner; pass a plugin-local id instead.");
        }

        return SettingsKeys.Plugin(pluginId, trimmed);
    }
}
