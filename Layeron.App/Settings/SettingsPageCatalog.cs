using Layeron.Contracts;
using Layeron.Contracts.UI;
using Layeron.Localization;
using Layeron.Plugin;

namespace Layeron.App.Settings;

/// <summary>
/// Aggregates host built-in pages and plugin-contributed pages. Contributions are validated when the
/// extension point adds them (an exception rolls the contribution back) and removed synchronously
/// with the plugin context. The catalog never holds page content or plugin types beyond the
/// contribution objects themselves.
/// </summary>
public sealed class SettingsPageCatalog : IDisposable
{
    private readonly Lock _gate = new();
    private readonly List<SettingsPageContribution> _builtins = [];
    private readonly Dictionary<string, SettingsPageContribution> _plugins = new(StringComparer.Ordinal);
    private readonly ExtensionPoint<SettingsPageContribution>? _point;
    private readonly IPluginLog? _log;
    private bool _disposed;

    public SettingsPageCatalog(PluginManager plugins, IPluginLog? log = null)
    {
        ArgumentNullException.ThrowIfNull(plugins);
        _log = log;
        _point = plugins.Points.GetPoint<SettingsPageContribution>();

        if (_point is null)
        {
            _log?.Warn(
                $"Settings page extension point '{SettingsKeys.SettingsPagesPoint}' is not defined; " +
                "plugin settings pages are unavailable.");
            return;
        }

        foreach (var contribution in _point.Contributions)
        {
            try
            {
                AddPluginContribution(contribution);
            }
            catch (Exception ex)
            {
                _log?.Error(
                    $"Ignoring invalid settings page '{contribution.Value?.Id ?? "<null>"}' " +
                    $"from plugin '{contribution.OwnerPluginId}': {ex.Message}",
                    ex);
            }
        }

        _point.Added += OnAdded;
        _point.Removed += OnRemoved;
    }

    public event Action? PagesChanged;

    public void AddBuiltin(SettingsPageContribution page)
    {
        ArgumentNullException.ThrowIfNull(page);
        page.Validate();
        if (!page.Id.StartsWith(SettingsKeys.HostPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Built-in settings page '{page.Id}' must use the '{SettingsKeys.HostPrefix}' id prefix.");
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_builtins.Any(existing => string.Equals(existing.Id, page.Id, StringComparison.Ordinal)) ||
                _plugins.ContainsKey(page.Id))
            {
                throw new InvalidOperationException($"Settings page '{page.Id}' is already registered.");
            }

            _builtins.Add(page);
        }

        RaisePagesChanged();
    }

    public IReadOnlyList<SettingsPageContribution> GetPages()
    {
        List<SettingsPageContribution> all;
        lock (_gate)
        {
            all = [.. _builtins, .. _plugins.Values];
        }

        var categoryOrder = all
            .GroupBy(page => CategoryOf(page))
            .Select(group => new { Category = group.Key, MinOrder = group.Min(page => page.Order) })
            .OrderBy(item => item.MinOrder)
            .ThenBy(item => item.Category, StringComparer.OrdinalIgnoreCase)
            .Select((item, index) => (item.Category, index))
            .ToDictionary(item => item.Category, item => item.index, StringComparer.Ordinal);

        return all
            .OrderBy(page => categoryOrder[CategoryOf(page)])
            .ThenBy(page => page.Order)
            .ThenBy(page => page.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(page => page.Id, StringComparer.Ordinal)
            .ToArray();
    }

    public SettingsPageContribution? Find(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;

        lock (_gate)
        {
            if (_plugins.TryGetValue(id, out var pluginPage))
                return pluginPage;
            return _builtins.FirstOrDefault(page => string.Equals(page.Id, id, StringComparison.Ordinal));
        }
    }

    private void OnAdded(ExtensionContribution<SettingsPageContribution> contribution)
    {
        try
        {
            AddPluginContribution(contribution);
        }
        catch (Exception ex)
        {
            _log?.Warn(
                $"Rejected settings page '{contribution.Value?.Id ?? "<null>"}' " +
                $"from plugin '{contribution.OwnerPluginId}': {ex.Message}");
            throw;
        }
    }

    private void AddPluginContribution(ExtensionContribution<SettingsPageContribution> contribution)
    {
        var page = contribution.Value
            ?? throw new InvalidOperationException("The settings page contribution is null.");
        page.Validate();

        var owner = contribution.OwnerPluginId;
        if (!string.Equals(owner, PluginDescriptor.HostSourceId, StringComparison.Ordinal))
        {
            var prefix = SettingsKeys.PluginOwnerPrefix(owner);
            if (!page.Id.StartsWith(prefix, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Settings page '{page.Id}' must use the id prefix '{prefix}' for plugin '{owner}'.");
            }
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_builtins.Any(existing => string.Equals(existing.Id, page.Id, StringComparison.Ordinal)) ||
                _plugins.ContainsKey(page.Id))
            {
                throw new InvalidOperationException($"Settings page '{page.Id}' is already registered.");
            }

            _plugins.Add(page.Id, page);
        }

        RaisePagesChanged();
    }

    private void OnRemoved(ExtensionContribution<SettingsPageContribution> contribution)
    {
        var removed = false;
        lock (_gate)
        {
            if (contribution.Value is { } page &&
                _plugins.TryGetValue(page.Id, out var existing) &&
                ReferenceEquals(existing, page))
            {
                _plugins.Remove(page.Id);
                removed = true;
            }
        }

        if (removed)
            RaisePagesChanged();
    }

    private void RaisePagesChanged()
    {
        if (PagesChanged is not { } handlers)
            return;

        foreach (var handler in handlers.GetInvocationList().Cast<Action>())
        {
            try
            {
                handler();
            }
            catch (Exception ex)
            {
                _log?.Error($"A settings page listener failed: {ex.Message}", ex);
            }
        }
    }

    private static string CategoryOf(SettingsPageContribution page) =>
        string.IsNullOrWhiteSpace(page.Category) ? I18n.T("category.other", "Other") : page.Category.Trim();

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            _builtins.Clear();
            _plugins.Clear();
            PagesChanged = null;
        }

        if (_point is not null)
        {
            _point.Added -= OnAdded;
            _point.Removed -= OnRemoved;
        }
    }
}
