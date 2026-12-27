using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Layeron.Contracts.UI;
using Layeron.Localization;
using Layeron.Plugin;

namespace Layeron.App.Settings;

/// <summary>
/// Single settings window: category navigation on the left, page header and a swappable content
/// host on the right. A fresh window is created on each open; closing it disposes all created page
/// content, so plugin controls never outlive a window session.
/// </summary>
public sealed class SettingsWindow : Window
{
    private readonly SettingsPageCatalog _catalog;
    private readonly IPluginLog? _log;
    private readonly NavigationList _nav = new();
    private readonly SettingsPageContentHost _contentHost;
    private readonly TextBlock _pageTitle = new()
    {
        FontSize = 16,
        FontWeight = FontWeight.SemiBold,
    };
    private readonly TextBlock _pageDescription = new()
    {
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 4, 0, 0),
    };
    private readonly Button _resetButton;
    private string? _currentPageId;
    private SettingsPageContribution? _currentPageContribution;
    private bool _suppressNav;
    private bool _closed;

    public SettingsWindow(SettingsPageCatalog catalog, Window owner, IPluginLog? log = null)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _log = log;
        _contentHost = new SettingsPageContentHost(log);

        Title = I18n.T("settings.window.title", "Settings");
        WindowSize = WindowSize.Resizable(860, 620, minWidth: 680, minHeight: 440);
        StartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Padding = new Thickness(0);
        if (owner.Icon is not null)
            Icon = owner.Icon;

        _resetButton = new Button()
            .Content(I18n.T("settings.action.resetDefaults", "Reset to Defaults"))
            .Padding(new Thickness(12, 4, 12, 4));
        _resetButton.IsVisible = false;
        _resetButton.VerticalAlignment = VerticalAlignment.Top;
        _resetButton.Margin = new Thickness(12, 0, 0, 0);
        _resetButton.Click += OnResetClicked;

        _nav.SelectionChanged += OnNavSelectionChanged;
        _nav.Background = Color.Transparent;
        _nav.BorderThickness = 0;
        _nav.Padding = new Thickness(6);

        var navPane = new Border
        {
            Child = _nav,
            BorderThickness = 0,
            NonUniformBorderThickness = new Thickness(0, 0, 1, 0),
        };
        navPane.WithTheme((theme, border) =>
        {
            border.Background = theme.Palette.WindowBackground.Lerp(
                theme.Palette.ButtonFace,
                theme.IsDark ? 0.35 : 0.55);
            border.BorderBrush = theme.Palette.ControlBorder;
        });

        var headerText = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 0,
        };
        headerText.Add(_pageTitle);
        headerText.Add(_pageDescription);

        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Star });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.Add(headerText);
        Grid.SetColumn(_resetButton, 1);
        headerGrid.Add(_resetButton);

        var header = new Border
        {
            Child = headerGrid,
            Padding = new Thickness(20, 16, 20, 12),
        };

        var right = new Grid();
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Star });
        Grid.SetRow(header, 0);
        Grid.SetRow(_contentHost.Host, 1);
        right.Add(header);
        right.Add(_contentHost.Host);

        var root = new Grid();
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Pixels(200) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Star });
        root.Add(navPane);
        Grid.SetColumn(navPane, 0);
        root.Add(right);
        Grid.SetColumn(right, 1);
        Content = root;

        _catalog.PagesChanged += OnPagesChanged;
        Closed += OnClosed;
        RefreshPages();
    }

    private void OnNavSelectionChanged(object? item)
    {
        if (_suppressNav || _closed)
            return;

        if (item is NavRow { PageId: { } pageId })
            ShowPage(pageId);
    }

    private void OnPagesChanged()
    {
        if (_closed)
            return;

        var dispatcher = Application.IsRunning ? Application.Current.Dispatcher : null;
        if (dispatcher is null || dispatcher.IsOnUIThread)
        {
            RefreshPages();
            return;
        }

        dispatcher.BeginInvoke(() =>
        {
            if (!_closed)
                RefreshPages();
        });
    }

    private void RefreshPages()
    {
        if (_closed)
            return;

        var pages = _catalog.GetPages();
        var ids = pages.Select(page => page.Id).ToHashSet(StringComparer.Ordinal);

        // Pages removed while the window was open (plugin unload/reload) release their content
        // first; hidden pages are disposed here too, not only the visible one.
        _contentHost.RemovePagesNotIn(ids);

        // A hot reload can replace a contribution with the same id before this refresh runs. The
        // old contribution's cached content (and its plugin types) must be released, not reused.
        if (_currentPageId is not null &&
            pages.FirstOrDefault(page => string.Equals(page.Id, _currentPageId, StringComparison.Ordinal)) is { } currentPage &&
            !ReferenceEquals(currentPage, _currentPageContribution))
        {
            _contentHost.Remove(_currentPageId);
        }

        if (_contentHost.CurrentPageId is null)
        {
            _currentPageId = null;
            _currentPageContribution = null;
        }

        var targetId = _currentPageId is not null && ids.Contains(_currentPageId)
            ? _currentPageId
            : pages.FirstOrDefault()?.Id;

        var rows = BuildNavigationRows(pages);
        _suppressNav = true;
        try
        {
            _nav.KindSelector = row => row is NavRow navRow ? navRow.Kind : NavigationItemKind.Item;
            _nav.ItemsSource = ItemsView.Create(rows, row => row.Title);
            _nav.SelectedIndex = targetId is null
                ? -1
                : rows.FindIndex(row => string.Equals(row.PageId, targetId, StringComparison.Ordinal));
        }
        finally
        {
            _suppressNav = false;
        }

        if (targetId is null)
        {
            ShowEmptyState();
        }
        else if (!string.Equals(_currentPageId, targetId, StringComparison.Ordinal))
        {
            ShowPage(targetId);
        }
    }

    private void ShowPage(string pageId)
    {
        if (_closed)
            return;

        if (string.Equals(_currentPageId, pageId, StringComparison.Ordinal) &&
            _contentHost.CurrentPageId == pageId)
        {
            return;
        }

        var page = _catalog.Find(pageId);
        if (page is null)
        {
            RefreshPages();
            return;
        }

        _currentPageId = pageId;
        _currentPageContribution = page;
        UpdateHeader(page);
        _contentHost.Show(page);
    }

    private void ShowEmptyState()
    {
        _currentPageId = null;
        _currentPageContribution = null;
        _pageTitle.Text = I18n.T("settings.window.title", "Settings");
        _pageDescription.Text = string.Empty;
        _pageDescription.IsVisible = false;
        _resetButton.IsVisible = false;
        _contentHost.ShowEmpty();
    }

    private void UpdateHeader(SettingsPageContribution page)
    {
        _pageTitle.Text = page.Title;
        _pageDescription.Text = page.Description ?? string.Empty;
        _pageDescription.IsVisible = !string.IsNullOrWhiteSpace(page.Description);
        _resetButton.IsVisible = page.Generated is not null;
    }

    private void OnResetClicked()
    {
        var page = _currentPageId is null ? null : _catalog.Find(_currentPageId);
        var generated = page?.Generated;
        if (generated is null)
            return;

        try
        {
            generated.Section.Reset();
        }
        catch (Exception ex)
        {
            _log?.Error($"Failed to reset settings page '{page!.Id}': {ex.Message}", ex);
        }
    }

    private void OnClosed()
    {
        if (_closed)
            return;

        _closed = true;
        _catalog.PagesChanged -= OnPagesChanged;
        _nav.SelectionChanged -= OnNavSelectionChanged;
        _contentHost.Dispose();
        _resetButton.Click -= OnResetClicked;
        _currentPageId = null;
        _currentPageContribution = null;
    }

    private static List<NavRow> BuildNavigationRows(IReadOnlyList<SettingsPageContribution> pages)
    {
        var rows = new List<NavRow>();
        string? currentCategory = null;

        foreach (var page in pages)
        {
            var category = string.IsNullOrWhiteSpace(page.Category) ? I18n.T("category.other", "Other") : page.Category.Trim();
            if (!string.Equals(category, currentCategory, StringComparison.Ordinal))
            {
                rows.Add(new NavRow(category, null, NavigationItemKind.Header));
                currentCategory = category;
            }

            rows.Add(new NavRow(page.Title, page.Id, NavigationItemKind.Item));
        }

        return rows;
    }

    private sealed record NavRow(string Title, string? PageId, NavigationItemKind Kind);
}
