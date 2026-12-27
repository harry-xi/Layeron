using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Layeron.Localization;

namespace Layeron.App.Settings;

/// <summary>
/// Manager for user-created workspace layout presets: apply, create from the current workspace,
/// overwrite, rename and delete. A fresh window is created on each open and never owns preset data.
/// </summary>
public sealed class LayoutPresetsWindow : Window
{
    private readonly ILayoutPresetHost _host;
    private readonly ListBox _list;
    private readonly TextBox _nameBox;
    private readonly TextBlock _status;
    private readonly Button _applyButton;
    private readonly Button _saveButton;
    private readonly Button _updateButton;
    private readonly Button _renameButton;
    private readonly Button _deleteButton;
    private readonly Button _closeButton;
    private List<LayoutPresetSettings> _presets = [];
    private bool _suppressSelection;
    private bool _closed;

    public LayoutPresetsWindow(ILayoutPresetHost host, Window owner, bool focusNewLayout = false)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        ArgumentNullException.ThrowIfNull(owner);

        Title = I18n.T("layoutManager.title", "Manage Layout Presets");
        WindowSize = WindowSize.Resizable(560, 440, minWidth: 440, minHeight: 340);
        StartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Padding = new Thickness(0);
        if (owner.Icon is not null)
            Icon = owner.Icon;

        _list = new ListBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            MinHeight = 140,
        };
        _list.SelectionChanged += _ => OnSelectionChanged();

        _nameBox = new TextBox
        {
            Placeholder = I18n.T("layoutManager.name.placeholder", "Layout name"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        _status = new TextBlock
        {
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 16,
        };
        _status.WithTheme((theme, text) =>
            text.Foreground = theme.Palette.WindowText.Lerp(theme.Palette.WindowBackground, 0.3));

        _applyButton = SmallButton(I18n.T("layoutManager.action.apply", "Apply"), ApplySelected);
        _saveButton = SmallButton(I18n.T("layoutManager.action.saveNew", "Save Current as New"), SaveAsNew);
        _updateButton = SmallButton(I18n.T("layoutManager.action.update", "Update Selected"), UpdateSelected);
        _renameButton = SmallButton(I18n.T("layoutManager.action.rename", "Rename"), RenameSelected);
        _deleteButton = SmallButton(I18n.T("layoutManager.action.delete", "Delete"), DeleteSelected);
        _closeButton = SmallButton(I18n.T("layoutManager.action.close", "Close"), Close);

        var form = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 8,
        };
        form.Add(new TextBlock
        {
            Text = I18n.T("layoutManager.list.label", "Saved Layouts"),
            FontSize = 12,
        });
        form.Add(_list);
        form.Add(new TextBlock
        {
            Text = I18n.T("layoutManager.name.label", "Layout Name"),
            FontSize = 12,
            Margin = new Thickness(0, 4, 0, 0),
        });
        form.Add(_nameBox);

        var actionRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        actionRow.Add(_applyButton);
        actionRow.Add(_saveButton);
        actionRow.Add(_updateButton);
        form.Add(actionRow);

        var manageRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        manageRow.Add(_renameButton);
        manageRow.Add(_deleteButton);
        form.Add(manageRow);

        form.Add(_status);

        var footer = new Border
        {
            Child = _closeButton,
            Padding = new Thickness(16, 10, 16, 12),
            BorderThickness = 0,
            NonUniformBorderThickness = new Thickness(0, 1, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        footer.WithTheme((theme, border) => border.BorderBrush = theme.Palette.ControlBorder);
        _closeButton.HorizontalAlignment = HorizontalAlignment.Right;

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Star });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var body = new Border
        {
            Child = form,
            Padding = new Thickness(16, 14, 16, 10),
        };
        root.Add(body);
        Grid.SetRow(footer, 1);
        root.Add(footer);
        Content = root;

        Loaded += () =>
        {
            if (focusNewLayout)
            {
                RefreshPresets(-1);
                _nameBox.Text = NextLayoutName();
                _nameBox.Focus();
                return;
            }

            var active = _host.ActiveLayoutPresetName;
            var selected = _presets.FindIndex(preset =>
                string.Equals(preset.Name, active, StringComparison.OrdinalIgnoreCase));
            if (selected < 0 && _presets.Count > 0)
                selected = 0;
            RefreshPresets(selected);
        };
        Closed += () => _closed = true;
        RefreshPresets(-1);
    }

    public ListBox List => _list;

    public TextBox NameBox => _nameBox;

    public string StatusText => _status.Text;

    private void RefreshPresets(int selectIndex)
    {
        _presets = [.. _host.GetLayoutPresets()];
        var names = _presets.Select(preset => preset.Name).ToArray();
        _suppressSelection = true;
        try
        {
            _list.ItemsSource = ItemsView.Create(names);
            if (selectIndex >= 0 && selectIndex < names.Length)
                _list.SelectedIndex = selectIndex;
            else if (names.Length > 0)
                _list.SelectedIndex = -1;
            else
                _list.SelectedIndex = -1;
        }
        finally
        {
            _suppressSelection = false;
        }

        if (_presets.Count == 0)
        {
            _nameBox.Text = string.Empty;
            SetStatus(I18n.T("layoutManager.empty", "No saved layouts yet."));
        }
        else if (selectIndex >= 0 && selectIndex < _presets.Count)
        {
            _nameBox.Text = _presets[selectIndex].Name;
        }

        UpdateButtonStates();
    }

    private void OnSelectionChanged()
    {
        if (_suppressSelection || _closed)
            return;

        var preset = SelectedPreset;
        if (preset is not null)
        {
            _nameBox.Text = preset.Name;
            SetStatus(string.Equals(preset.Name, _host.ActiveLayoutPresetName, StringComparison.OrdinalIgnoreCase)
                ? I18n.T("layoutManager.status.active", "Active layout: {0}", preset.Name)
                : string.Empty);
        }

        UpdateButtonStates();
    }

    private LayoutPresetSettings? SelectedPreset
    {
        get
        {
            var index = _list.SelectedIndex;
            return index >= 0 && index < _presets.Count ? _presets[index] : null;
        }
    }

    private void UpdateButtonStates()
    {
        var hasSelection = SelectedPreset is not null;
        _applyButton.IsEnabled = hasSelection;
        _updateButton.IsEnabled = hasSelection;
        _renameButton.IsEnabled = hasSelection;
        _deleteButton.IsEnabled = hasSelection;
        _saveButton.IsEnabled = !_closed;
    }

    private void SetStatus(string message) => _status.Text = message;

    private string NextLayoutName()
    {
        for (var index = 1; ; index++)
        {
            var candidate = I18n.T("layoutManager.defaultName", "Layout {0}", index);
            if (!_presets.Any(preset =>
                    string.Equals(preset.Name, candidate, StringComparison.OrdinalIgnoreCase)))
            {
                return candidate;
            }
        }
    }

    private void ApplySelected()
    {
        var preset = SelectedPreset;
        if (preset is null)
            return;

        var error = _host.ApplyLayoutPreset(preset.Name);
        if (error is not null)
        {
            SetStatus(error);
            return;
        }

        RefreshPresets(_list.SelectedIndex);
        SetStatus(I18n.T("layoutManager.status.applied", "Applied layout \u201c{0}\u201d.", preset.Name));
    }

    private void SaveAsNew()
    {
        var name = _nameBox.Text;
        var error = _host.SaveCurrentLayoutAsPreset(name);
        if (error is not null)
        {
            SetStatus(error);
            return;
        }

        var savedName = name.Trim();
        RefreshPresets(FindIndex(savedName));
        SetStatus(I18n.T("layoutManager.status.saved", "Saved layout \u201c{0}\u201d.", savedName));
    }

    private void UpdateSelected()
    {
        var preset = SelectedPreset;
        if (preset is null)
            return;

        var error = _host.UpdateLayoutPreset(preset.Name);
        if (error is not null)
        {
            SetStatus(error);
            return;
        }

        var index = _list.SelectedIndex;
        RefreshPresets(index);
        SetStatus(I18n.T("layoutManager.status.updated", "Updated layout \u201c{0}\u201d.", preset.Name));
    }

    private void RenameSelected()
    {
        var preset = SelectedPreset;
        if (preset is null)
            return;

        var newName = _nameBox.Text.Trim();
        var error = _host.RenameLayoutPreset(preset.Name, newName);
        if (error is not null)
        {
            SetStatus(error);
            return;
        }

        RefreshPresets(FindIndex(newName));
        SetStatus(I18n.T("layoutManager.status.renamed", "Renamed \u201c{0}\u201d to \u201c{1}\u201d.", preset.Name, newName));
    }

    private void DeleteSelected()
    {
        var preset = SelectedPreset;
        if (preset is null)
            return;

        var index = _list.SelectedIndex;
        var error = _host.DeleteLayoutPreset(preset.Name);
        if (error is not null)
        {
            SetStatus(error);
            return;
        }

        var nextIndex = Math.Min(index, _presets.Count - 2);
        if (nextIndex < 0)
            nextIndex = -1;
        RefreshPresets(nextIndex);
        SetStatus(I18n.T("layoutManager.status.deleted", "Deleted layout \u201c{0}\u201d.", preset.Name));
    }

    private int FindIndex(string name)
    {
        for (var i = 0; i < _presets.Count; i++)
        {
            if (string.Equals(_presets[i].Name, name, StringComparison.OrdinalIgnoreCase))
                return i;
        }

        return -1;
    }

    private static Button SmallButton(string text, Action action)
    {
        var button = new Button().Content(text);
        button.Padding = new Thickness(10, 3, 10, 3);
        button.MinHeight = 24;
        button.Click += action;
        return button;
    }
}
