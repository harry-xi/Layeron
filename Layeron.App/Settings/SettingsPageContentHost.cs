using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Layeron.Contracts.UI;
using Layeron.Localization;
using Layeron.Plugin;

namespace Layeron.App.Settings;

/// <summary>
/// Owns the content of one settings window session. This is the single place where the lifecycle
/// of <see cref="SettingsPageContribution.ContentFactory"/> is enforced:
/// <list type="bullet">
/// <item>The factory is invoked lazily the first time the page is shown, at most once per window
/// session, and only for pages the user actually visits.</item>
/// <item>Content stays cached across page switches; switching only detaches it from the visual
/// tree (the host sets its child to null before attaching another).</item>
/// <item>Content is disposed exactly once: when the contribution disappears (plugin unload /
/// reload) or when the window session closes. Disposal always happens after detaching.</item>
/// <item>Factories that return null or throw produce a host-owned error message instead; the host
/// never throws out of a content lifecycle transition.</item>
/// </list>
/// </summary>
public sealed class SettingsPageContentHost : IDisposable
{
    private readonly IPluginLog? _log;
    private readonly Border _host = new()
    {
        Background = Color.Transparent,
        BorderThickness = 0,
        Padding = new Thickness(20, 4, 20, 16),
    };
    private readonly TextBlock _emptyMessage = new()
    {
        Text = I18n.T("settings.empty", "No settings pages are available."),
        FontSize = 12,
        Margin = new Thickness(0, 8, 0, 8),
    };
    private readonly Dictionary<string, PageSession> _sessions = new(StringComparer.Ordinal);
    private bool _disposed;

    public SettingsPageContentHost(IPluginLog? log = null)
    {
        _log = log;
    }

    public UIElement Host => _host;

    public string? CurrentPageId { get; private set; }

    public UIElement? CurrentContent => _host.Child;

    /// <summary>Shows a page, creating its content lazily if necessary. Returns false for the already-shown page.</summary>
    public bool Show(SettingsPageContribution page)
    {
        ArgumentNullException.ThrowIfNull(page);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (string.Equals(CurrentPageId, page.Id, StringComparison.Ordinal) &&
            _host.Child is not null &&
            !ReferenceEquals(_host.Child, _emptyMessage))
        {
            return false;
        }

        DetachCurrentContent();
        CurrentPageId = page.Id;
        var session = GetOrCreateSession(page);

        try
        {
            _host.Child = session.Root;
        }
        catch (Exception ex)
        {
            _log?.Error($"Failed to attach settings page '{page.Id}': {ex.Message}", ex);
            _sessions.Remove(page.Id);
            DisposeOwner(page.Id, session);
            var message = CreateMessage(I18n.T("settings.page.attachFailed", "Unable to display settings page: {0}", ex.Message));
            session = new PageSession(page.Id) { Root = message, Owner = message };
            _sessions[page.Id] = session;
            _host.Child = message;
        }

        return true;
    }

    public void ShowEmpty()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        DetachCurrentContent();
        CurrentPageId = null;
        _host.Child = _emptyMessage;
    }

    /// <summary>Disposes and forgets cached pages that are no longer registered.</summary>
    public void RemovePagesNotIn(IReadOnlySet<string> livePageIds)
    {
        ArgumentNullException.ThrowIfNull(livePageIds);
        if (_disposed)
            return;

        foreach (var id in _sessions.Keys.Where(id => !livePageIds.Contains(id)).ToArray())
            RemoveCore(id);
    }

    public bool Remove(string pageId)
    {
        if (_disposed)
            return false;

        return RemoveCore(pageId);
    }

    private bool RemoveCore(string pageId)
    {
        if (!_sessions.Remove(pageId, out var session))
            return false;

        if (ReferenceEquals(_host.Child, session.Root))
            _host.Child = null;
        if (string.Equals(CurrentPageId, pageId, StringComparison.Ordinal))
            CurrentPageId = null;

        DisposeOwner(pageId, session);
        return true;
    }

    private PageSession GetOrCreateSession(SettingsPageContribution page)
    {
        if (_sessions.TryGetValue(page.Id, out var existing))
            return existing;

        var session = new PageSession(page.Id);
        try
        {
            if (page.Generated is { } generated)
            {
                var view = new GeneratedSettingsPageView(generated, Warning);
                session.Root = view.Root;
                session.Owner = view;
            }
            else if (page.ContentFactory is { } factory)
            {
                var content = factory();
                if (content is null)
                {
                    var message = CreateMessage(I18n.T("settings.page.noContentFactory", "The settings page returned no content."));
                    session.Root = message;
                    session.Owner = message;
                }
                else
                {
                    session.Root = content;
                    session.Owner = content as IDisposable;
                }
            }
            else
            {
                var message = CreateMessage(I18n.T("settings.page.noContent", "The settings page has no content."));
                session.Root = message;
                session.Owner = message;
            }
        }
        catch (Exception ex)
        {
            _log?.Error($"Failed to create settings page '{page.Id}': {ex.Message}", ex);
            var message = CreateMessage(I18n.T("settings.page.createFailed", "Failed to create settings page: {0}", ex.Message));
            session.Root = message;
            session.Owner = message;
        }

        _sessions[page.Id] = session;
        return session;
    }

    private void DisposeOwner(string pageId, PageSession session)
    {
        var owner = session.Owner;
        var root = session.Root;
        session.Owner = null;
        session.Root = null;

        try
        {
            if (owner is not null)
                owner.Dispose();
            else if (root is IDisposable disposable)
                disposable.Dispose();
        }
        catch (Exception ex)
        {
            _log?.Error($"Failed to dispose settings page '{pageId}': {ex.Message}", ex);
        }
    }

    private void DetachCurrentContent()
    {
        if (_host.Child is not null)
            _host.Child = null;
    }

    private TextBlock CreateMessage(string text) => new()
    {
        Text = text,
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 8, 0, 8),
    };

    private void Warning(string message) => _log?.Warn(message);

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        DetachCurrentContent();
        foreach (var id in _sessions.Keys.ToArray())
        {
            if (_sessions.Remove(id, out var session))
                DisposeOwner(id, session);
        }

        CurrentPageId = null;
        _emptyMessage.Dispose();
    }

    private sealed class PageSession(string id)
    {
        public string Id { get; } = id;

        public UIElement? Root { get; set; }

        public IDisposable? Owner { get; set; }
    }
}
