using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Layeron.Contracts;
using Layeron.Localization;
using Layeron.Plugin;

namespace Layeron.App.Settings;

/// <summary>
/// Language selector backed by <see cref="LocalizationService.AvailableLanguages"/>. Selecting a
/// language persists the culture immediately; the host applies it after the next restart so every
/// control can rebuild with the new catalog.
/// </summary>
public sealed class LanguageSettingsPageView : UserControl
{
    private readonly ISettingsSection<LanguageSettings> _section;
    private readonly IPluginLog? _log;
    private readonly IReadOnlyList<LanguageInfo> _languages;
    private readonly StackPanel _root;
    private readonly ComboBox _combo;
    private readonly int[] _indexByLanguage;
    private int _selectedIndex;
    private bool _syncing;
    private bool _disposed;

    public LanguageSettingsPageView(
        ISettingsSection<LanguageSettings> section,
        LocalizationService localization,
        IPluginLog? log = null)
    {
        _section = section ?? throw new ArgumentNullException(nameof(section));
        ArgumentNullException.ThrowIfNull(localization);
        _log = log;
        _languages = localization.AvailableLanguages;

        _combo = new ComboBox
        {
            ItemsSource = ItemsView.Create(_languages.Select(FormatLanguage).ToArray()),
            Width = 280,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        _indexByLanguage = Enumerable.Range(0, _languages.Count).ToArray();

        var hint = new TextBlock
        {
            Text = I18n.T(
                "settings.language.hint",
                "Language changes take effect after restarting Layeron. Additional languages can be added as JSON language files in the locales folder."),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0),
        };
        hint.WithTheme((theme, text) =>
            text.Foreground = theme.Palette.WindowText.Lerp(theme.Palette.WindowBackground, 0.3));

        _root = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Margin = new Thickness(0, 4, 8, 16),
        };
        _root.Add(new TextBlock
        {
            Text = I18n.T("settings.language.label", "Display Language"),
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 6),
        });
        _root.Add(_combo);
        _root.Add(hint);

        _section.Changed += OnSectionChanged;
        _combo.SelectionChanged += OnSelectionChanged;
        SyncSelection();
        Content = _root;
    }

    private static string FormatLanguage(LanguageInfo language) =>
        string.IsNullOrWhiteSpace(language.DisplayName) ||
        string.Equals(language.DisplayName, language.CultureName, StringComparison.OrdinalIgnoreCase)
            ? language.CultureName
            : $"{language.DisplayName} ({language.CultureName})";

    private void SyncSelection()
    {
        var requested = _section.Value.Culture;
        var index = -1;
        for (var i = 0; i < _languages.Count; i++)
        {
            if (string.Equals(_languages[i].CultureName, requested, StringComparison.OrdinalIgnoreCase))
            {
                index = i;
                break;
            }
        }

        if (index < 0 && _languages.Count > 0)
            index = 0;

        _selectedIndex = index;
        _syncing = true;
        try
        {
            _combo.SelectedIndex = index;
        }
        finally
        {
            _syncing = false;
        }
    }

    private void OnSelectionChanged(object? _)
    {
        if (_syncing || _disposed)
            return;

        var index = _combo.SelectedIndex;
        if (index < 0 || index >= _indexByLanguage.Length || index >= _languages.Count)
            return;

        _selectedIndex = index;
        try
        {
            _section.Update(settings => settings.Culture = _languages[index].CultureName);
        }
        catch (Exception ex)
        {
            _log?.Warn($"Failed to save language selection: {ex.Message}");
        }
    }

    private void OnSectionChanged(object? sender, EventArgs e)
    {
        if (_disposed)
            return;

        SyncSelection();
    }

    protected override void OnDispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _section.Changed -= OnSectionChanged;
        _combo.SelectionChanged -= OnSelectionChanged;
        _root.Dispose();
        base.OnDispose();
    }
}
