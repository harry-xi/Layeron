using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Layeron.App.Input;
using Layeron.Contracts.UI;
using Layeron.Localization;
using Layeron.Plugin;

namespace Layeron.App.Settings;

/// <summary>
/// Settings page for application commands and interaction gestures. Commands are recorded as a
/// single keyboard shortcut. Interactions are edited as two independent parts — modifier/keyboard
/// condition and mouse trigger — so the user records a key (or toggles modifier chips) and picks
/// the mouse action from a dropdown instead of performing a gesture inside a capture box.
/// </summary>
public sealed class KeybindingsSettingsPageView : UserControl
{
    private static string[] FilterLabels() =>
    [
        I18n.T("keybindings.filter.all", "All"),
        I18n.T("keybindings.filter.modified", "Modified"),
        I18n.T("keybindings.filter.conflicts", "Conflicts"),
        I18n.T("keybindings.filter.commands", "Commands Only"),
        I18n.T("keybindings.filter.interactions", "Interactions Only"),
        I18n.T("keybindings.filter.plugins", "Plugins"),
    ];

    private static string[] MouseTriggerLabels() =>
    [
        I18n.T("keybindings.mouse.none", "None (keyboard press / hold)"),
        I18n.T("keybindings.mouse.wheel", "Wheel"),
        I18n.T("keybindings.mouse.left", "Left Button"),
        I18n.T("keybindings.mouse.right", "Right Button"),
        I18n.T("keybindings.mouse.middle", "Middle Button"),
    ];

    private enum EditKind
    {
        None,
        Command,
        Interaction,
    }

    private readonly InputBindingService _service;
    private readonly IPluginLog? _log;

    private readonly Grid _root = new();
    private readonly TextBox _search;
    private readonly ComboBox _filter;
    private readonly Button _resetAll;
    private readonly TextBlock _status = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap };
    private readonly Border _banner;
    private readonly TextBlock _bannerText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _editorPanel = new() { Orientation = Orientation.Vertical, Spacing = 6 };
    private readonly CheckBox _ctrlCheck;
    private readonly CheckBox _altCheck;
    private readonly CheckBox _shiftCheck;
    private readonly CheckBox _metaCheck;
    private readonly TextBlock _editorKeyText = new() { Width = 120, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _recordKeyButton;
    private readonly Button _clearKeyButton;
    private readonly ComboBox _mouseCombo;
    private readonly TextBlock _editorPreview = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _editorHint = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap };
    private readonly Button _applyButton;
    private readonly Button _confirmButton;
    private readonly Button _cancelButton;
    private readonly StackPanel _list = new() { Orientation = Orientation.Vertical, Margin = new Thickness(0, 0, 8, 16) };

    private EditKind _editKind;
    private string? _editId;
    private string? _editTitle;
    private string? _pendingPortable;
    private List<string>? _pendingValues;
    private IReadOnlyList<string>? _pendingConflicts;
    private Window? _keyCaptureWindow;
    private Action<KeyEventArgs>? _keyCaptureHandler;
    private bool _recordingInteractionKey;
    private bool _editAllowSpaceKey;
    private ModifierKeys _editorModifiers;
    private Key _editorKey = Key.None;
    private InteractionTrigger? _editorMouseTrigger;
    private bool _syncingEditor;
    private bool _disposed;

    public KeybindingsSettingsPageView(InputBindingService service, IPluginLog? log = null)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _log = log;

        _search = new TextBox
        {
            Placeholder = I18n.T("keybindings.search.placeholder", "Search commands, interactions, or shortcuts"),
            Width = 260,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        _filter = new ComboBox
        {
            ItemsSource = ItemsView.Create(FilterLabels()),
            Width = 120,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        _resetAll = SmallButton(I18n.T("keybindings.action.resetAll", "Reset All to Defaults"), ResetAll);

        _ctrlCheck = new CheckBox { IsChecked = false }.Content("Ctrl");
        _altCheck = new CheckBox { IsChecked = false }.Content("Alt");
        _shiftCheck = new CheckBox { IsChecked = false }.Content("Shift");
        _metaCheck = new CheckBox { IsChecked = false }.Content("Win");
        _ctrlCheck.VerticalAlignment = VerticalAlignment.Center;
        _altCheck.VerticalAlignment = VerticalAlignment.Center;
        _shiftCheck.VerticalAlignment = VerticalAlignment.Center;
        _metaCheck.VerticalAlignment = VerticalAlignment.Center;
        _ctrlCheck.CheckedChanged += value => OnEditorModifierChanged(ModifierKeys.Control, value == true);
        _altCheck.CheckedChanged += value => OnEditorModifierChanged(ModifierKeys.Alt, value == true);
        _shiftCheck.CheckedChanged += value => OnEditorModifierChanged(ModifierKeys.Shift, value == true);
        _metaCheck.CheckedChanged += value => OnEditorModifierChanged(ModifierKeys.Meta, value == true);

        _recordKeyButton = SmallButton(I18n.T("keybindings.action.recordKey", "Record Key"), BeginInteractionKeyCapture);
        _clearKeyButton = SmallButton(I18n.T("keybindings.action.clearKey", "Clear Key"), ClearEditorKey);
        _mouseCombo = new ComboBox
        {
            ItemsSource = ItemsView.Create(MouseTriggerLabels()),
            Width = 190,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        _mouseCombo.SelectionChanged += _ => OnEditorMouseChanged();
        _editorHint.WithTheme((theme, text) =>
            text.Foreground = theme.Palette.WindowText.Lerp(theme.Palette.WindowBackground, 0.3));

        var modifierRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        modifierRow.Add(new TextBlock { Text = I18n.T("keybindings.label.modifiers", "Modifiers"), Width = 64, VerticalAlignment = VerticalAlignment.Center });
        modifierRow.Add(_ctrlCheck);
        modifierRow.Add(_altCheck);
        modifierRow.Add(_shiftCheck);
        modifierRow.Add(_metaCheck);

        var keyRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        keyRow.Add(new TextBlock { Text = I18n.T("keybindings.label.key", "Key"), Width = 64, VerticalAlignment = VerticalAlignment.Center });
        keyRow.Add(_editorKeyText);
        keyRow.Add(_recordKeyButton);
        keyRow.Add(_clearKeyButton);

        var mouseRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        mouseRow.Add(new TextBlock { Text = I18n.T("keybindings.label.mouseAction", "Mouse Action"), Width = 64, VerticalAlignment = VerticalAlignment.Center });
        mouseRow.Add(_mouseCombo);

        _editorPanel.Add(modifierRow);
        _editorPanel.Add(keyRow);
        _editorPanel.Add(mouseRow);
        _editorPanel.Add(_editorPreview);
        _editorPanel.Add(_editorHint);
        _editorPanel.IsVisible = false;

        _applyButton = SmallButton(I18n.T("keybindings.action.apply", "Apply"), ApplyInteractionEditor);
        _confirmButton = SmallButton(I18n.T("keybindings.action.assignAnyway", "Assign Anyway"), ConfirmPending);
        _cancelButton = SmallButton(I18n.T("keybindings.action.cancel", "Cancel"), () => CancelEditing());

        var bannerButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
        };
        bannerButtons.Add(_applyButton);
        bannerButtons.Add(_confirmButton);
        bannerButtons.Add(_cancelButton);

        var bannerContent = new StackPanel { Orientation = Orientation.Vertical };
        bannerContent.Add(_bannerText);
        bannerContent.Add(_editorPanel);
        bannerContent.Add(bannerButtons);

        _banner = new Border
        {
            IsVisible = false,
            Padding = new Thickness(10),
            Margin = new Thickness(0, 0, 0, 8),
            CornerRadius = 4,
            BorderThickness = 1,
            Child = bannerContent,
        };
        _banner.WithTheme((theme, border) =>
        {
            border.Background = theme.Palette.ContainerBackground;
            border.BorderBrush = theme.Palette.ControlBorder;
        });

        var topBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(0, 0, 8, 8),
        };
        topBar.Add(_search);
        topBar.Add(_filter);
        topBar.Add(_resetAll);

        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Star });

        _root.Add(topBar);
        Grid.SetRow(_banner, 1);
        _root.Add(_banner);
        _status.Margin = new Thickness(0, 0, 8, 6);
        Grid.SetRow(_status, 2);
        _root.Add(_status);

        var scroller = new ScrollViewer
        {
            VerticalScroll = ScrollMode.Auto,
            HorizontalScroll = ScrollMode.Disabled,
            Padding = new Thickness(0),
            Content = _list,
        };
        Grid.SetRow(scroller, 3);
        _root.Add(scroller);

        _status.WithTheme((theme, text) =>
            text.Foreground = theme.Palette.WindowText.Lerp(theme.Palette.WindowBackground, 0.25));

        _search.TextChanged += OnSearchChanged;
        _filter.SelectionChanged += OnFilterChanged;
        _service.Changed += OnServiceChanged;

        _filter.SelectedIndex = 0;
        RefreshRows();
        Content = _root;
    }

    public UIElement Root => _root;

    private void OnServiceChanged()
    {
        if (_disposed)
            return;
        RefreshRows();
    }

    private void OnSearchChanged(string _) => RefreshRows();

    private void OnFilterChanged(object? _) => RefreshRows();

    // ── List rendering ────────────────────────────────────────────────

    private void RefreshRows()
    {
        if (_disposed)
            return;

        foreach (var child in _list.Children.ToArray())
        {
            _list.Remove(child);
            if (child is FrameworkElement element)
                element.Dispose();
        }

        var commands = _service.GetCommandBindings();
        var interactions = _service.GetInteractionBindings();
        var query = _search.Text?.Trim() ?? string.Empty;
        var filterIndex = _filter.SelectedIndex;

        var includeCommands = filterIndex is not 4;
        var includeInteractions = filterIndex is not 3;

        var commandTitles = commands.ToDictionary(c => c.Id, c => c.Title, StringComparer.Ordinal);
        var interactionTitles = interactions.ToDictionary(i => i.ActionId, i => i.Title, StringComparer.Ordinal);

        var visibleCommands = commands
            .Where(command => includeCommands && MatchesFilter(command.IsOverridden, command.ConflictWith.Count > 0, command.IsHost, filterIndex))
            .Where(command => MatchesSearch(
                query,
                command.Id,
                command.Title,
                command.Description,
                command.Category,
                command.ConfiguredKeys,
                command.EffectiveKeys,
                isInteraction: false))
            .ToArray();

        var visibleInteractions = interactions
            .Where(interaction => includeInteractions && MatchesFilter(interaction.IsOverridden, interaction.ConflictWith.Count > 0, interaction.IsHost, filterIndex))
            .Where(interaction => MatchesSearch(
                query,
                interaction.ActionId,
                interaction.Title,
                interaction.Description,
                interaction.Category,
                interaction.ConfiguredGestures,
                interaction.EffectiveGestures,
                isInteraction: true))
            .ToArray();

        if (visibleCommands.Length == 0 && visibleInteractions.Length == 0)
        {
            _list.Add(new TextBlock
            {
                Text = I18n.T("keybindings.empty", "No matching items"),
                FontSize = 12,
                Margin = new Thickness(0, 12, 0, 8),
            });
            return;
        }

        if (visibleCommands.Length > 0)
        {
            AddSectionHeader(_list, I18n.T("keybindings.section.commands", "Command Shortcuts"));
            AddCommandGroups(visibleCommands, commandTitles, interactionTitles);
        }

        if (visibleInteractions.Length > 0)
        {
            AddSectionHeader(_list, I18n.T("keybindings.section.interactions", "View & Tool Interactions"));
            AddInteractionGroups(visibleInteractions, commandTitles, interactionTitles);
        }
    }

    private void AddCommandGroups(
        IReadOnlyList<CommandBindingInfo> commands,
        IReadOnlyDictionary<string, string> commandTitles,
        IReadOnlyDictionary<string, string> interactionTitles)
    {
        foreach (var group in GroupByCategory(commands, command => command.Category))
        {
            AddCategoryHeader(_list, group.Key);
            foreach (var command in group.Value)
            {
                var bindingText = command.IsDisabled || command.ConfiguredKeys.Count == 0
                    ? I18n.T("common.unbound", "Unbound")
                    : string.Join(" / ", command.ConfiguredKeys.Select(InputBindingService.FormatCommandShortcut));

                var status = BuildStatus(
                    command.IsDisabled,
                    command.IsOverridden,
                    command.EffectiveKeys.Count == 0 && !command.IsDisabled,
                    command.ConflictWith,
                    commandTitles,
                    interactionTitles);

                _list.Add(BuildRow(
                    command.Title,
                    command.Description,
                    bindingText,
                    status,
                    command.IsOverridden,
                    I18n.T("keybindings.action.record", "Record"),
                    () => StartEditingCommand(command),
                    () => ClearCommand(command.Id),
                    () => ResetCommand(command.Id)));
            }
        }
    }

    private void AddInteractionGroups(
        IReadOnlyList<InteractionBindingInfo> interactions,
        IReadOnlyDictionary<string, string> commandTitles,
        IReadOnlyDictionary<string, string> interactionTitles)
    {
        foreach (var group in GroupByCategory(interactions, interaction => interaction.Category))
        {
            AddCategoryHeader(_list, group.Key);
            foreach (var interaction in group.Value)
            {
                var bindingText = interaction.IsDisabled || interaction.ConfiguredGestures.Count == 0
                    ? I18n.T("common.unbound", "Unbound")
                    : string.Join(" / ", interaction.ConfiguredGestures.Select(InputBindingService.FormatInteractionGesture));

                var status = BuildStatus(
                    interaction.IsDisabled,
                    interaction.IsOverridden,
                    interaction.EffectiveGestures.Count == 0 && !interaction.IsDisabled,
                    interaction.ConflictWith,
                    commandTitles,
                    interactionTitles);

                _list.Add(BuildRow(
                    interaction.Title,
                    interaction.Description,
                    bindingText,
                    status,
                    interaction.IsOverridden,
                    I18n.T("keybindings.action.edit", "Edit"),
                    () => StartEditingInteraction(interaction),
                    () => ClearInteraction(interaction.ActionId),
                    () => ResetInteraction(interaction.ActionId)));
            }
        }
    }

    private UIElement BuildRow(
        string title,
        string? description,
        string bindingText,
        string status,
        bool isOverridden,
        string actionText,
        Action action,
        Action clear,
        Action reset)
    {
        var row = new Grid
        {
            Margin = new Thickness(0, 3, 0, 3),
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Pixels(230) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Star });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var labels = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 1,
            VerticalAlignment = VerticalAlignment.Center,
        };
        labels.Add(new TextBlock { Text = title, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrWhiteSpace(description))
        {
            var desc = new TextBlock { Text = description, FontSize = 11, TextWrapping = TextWrapping.Wrap };
            desc.WithTheme((theme, text) =>
                text.Foreground = theme.Palette.WindowText.Lerp(theme.Palette.WindowBackground, 0.35));
            labels.Add(desc);
        }
        row.Add(labels);

        var bindingPanel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 1,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 8, 0),
        };
        bindingPanel.Add(new TextBlock { Text = bindingText, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrWhiteSpace(status))
        {
            var statusText = new TextBlock { Text = status, FontSize = 11, TextWrapping = TextWrapping.Wrap };
            statusText.WithTheme((theme, text) =>
                text.Foreground = theme.Palette.WindowText.Lerp(theme.Palette.WindowBackground, 0.3));
            bindingPanel.Add(statusText);
        }
        Grid.SetColumn(bindingPanel, 1);
        row.Add(bindingPanel);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
        };
        buttons.Add(SmallButton(actionText, action));
        buttons.Add(SmallButton(I18n.T("keybindings.action.clear", "Clear"), clear));
        var resetButton = SmallButton(I18n.T("keybindings.action.reset", "Reset to Default"), reset);
        resetButton.IsVisible = isOverridden;
        buttons.Add(resetButton);
        Grid.SetColumn(buttons, 2);
        row.Add(buttons);

        return row;
    }

    private static string BuildStatus(
        bool isDisabled,
        bool isOverridden,
        bool hasNoEffectiveBinding,
        IReadOnlyList<string> conflicts,
        IReadOnlyDictionary<string, string> commandTitles,
        IReadOnlyDictionary<string, string> interactionTitles)
    {
        var parts = new List<string>();
        if (isDisabled)
            parts.Add(I18n.T("keybindings.status.disabledCustom", "Disabled (custom)"));
        else if (isOverridden)
            parts.Add(I18n.T("keybindings.status.modified", "Modified"));

        if (conflicts.Count > 0)
        {
            var names = conflicts.Select(id =>
                commandTitles.TryGetValue(id, out var commandTitle) ? commandTitle
                : interactionTitles.TryGetValue(id, out var interactionTitle) ? interactionTitle
                : id);
            parts.Add(I18n.T(
                "keybindings.status.conflict",
                "Conflict: {0}",
                string.Join(I18n.T("common.listSeparator", ", "), names)));
            if (hasNoEffectiveBinding)
                parts.Add(I18n.T("keybindings.status.shadowed", "Currently overridden"));
        }

        return string.Join(" · ", parts);
    }

    private static IEnumerable<KeyValuePair<string, List<T>>> GroupByCategory<T>(IEnumerable<T> items, Func<T, string> categoryOf)
    {
        var groups = new List<(string Category, List<T> Items)>();
        foreach (var item in items)
        {
            var category = categoryOf(item);
            if (string.IsNullOrWhiteSpace(category))
                category = I18n.T("category.other", "Other");
            var index = groups.FindIndex(group => string.Equals(group.Category, category, StringComparison.Ordinal));
            if (index < 0)
                groups.Add((category, [item]));
            else
                groups[index].Items.Add(item);
        }

        return groups.Select(group => new KeyValuePair<string, List<T>>(group.Category, group.Items));
    }

    private static void AddSectionHeader(Panel parent, string text) =>
        parent.Add(new TextBlock
        {
            Text = text,
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            Margin = new Thickness(0, 4, 0, 4),
        });

    private static void AddCategoryHeader(Panel parent, string text) =>
        parent.Add(new TextBlock
        {
            Text = text,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Margin = new Thickness(0, 10, 0, 3),
        });

    private static bool MatchesFilter(bool isOverridden, bool hasConflict, bool isHost, int filterIndex) => filterIndex switch
    {
        1 => isOverridden,
        2 => hasConflict,
        5 => !isHost,
        _ => true,
    };

    private static bool MatchesSearch(
        string query,
        string id,
        string title,
        string? description,
        string category,
        IReadOnlyList<string> configured,
        IReadOnlyList<string> effective,
        bool isInteraction)
    {
        if (query.Length == 0)
            return true;

        if (Contains(id, query) || Contains(title, query) || Contains(description, query) || Contains(category, query))
            return true;

        foreach (var value in configured.Concat(effective))
        {
            if (Contains(value, query))
                return true;
            if (isInteraction
                ? Contains(InputBindingService.FormatInteractionGesture(value), query)
                : Contains(InputBindingService.FormatCommandShortcut(value), query))
            {
                return true;
            }
        }

        return false;

        static bool Contains(string? value, string text) =>
            value is not null && value.Contains(text, StringComparison.OrdinalIgnoreCase);
    }

    private static Button SmallButton(string text, Action onClick)
    {
        var button = new Button().Content(text);
        button.Padding = new Thickness(8, 2, 8, 2);
        button.MinHeight = 24;
        button.Click += () => onClick();
        return button;
    }

    // ── Mutations ─────────────────────────────────────────────────────

    private void ClearCommand(string commandId)
    {
        try
        {
            _service.SetCommandBinding(commandId, []);
            SetStatus(I18n.T("keybindings.statusMessage.commandCleared", "Custom shortcut cleared for this command"));
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message);
        }
    }

    private void ResetCommand(string commandId)
    {
        try
        {
            _service.ResetCommandBinding(commandId);
            SetStatus(I18n.T("keybindings.statusMessage.commandReset", "Default shortcut restored for this command"));
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message);
        }
    }

    private void ClearInteraction(string actionId)
    {
        try
        {
            _service.SetInteractionBinding(actionId, []);
            SetStatus(I18n.T("keybindings.statusMessage.interactionCleared", "Custom gesture disabled for this interaction"));
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message);
        }
    }

    private void ResetInteraction(string actionId)
    {
        try
        {
            _service.ResetInteractionBinding(actionId);
            SetStatus(I18n.T("keybindings.statusMessage.interactionReset", "Default gesture restored for this interaction"));
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message);
        }
    }

    private void ResetAll()
    {
        if (_disposed)
            return;
        try
        {
            CancelEditing(refresh: false);
            _service.ResetAllOverrides();
            SetStatus(I18n.T("keybindings.statusMessage.allReset", "All shortcuts and interaction gestures restored to defaults"));
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message);
        }
    }

    // ── Command recording ─────────────────────────────────────────────

    private void StartEditingCommand(CommandBindingInfo command)
    {
        if (_disposed)
            return;

        CancelEditing(refresh: false);
        if (!TryBeginKeyCapture(OnCommandKeyDown))
        {
            SetStatus(I18n.T("keybindings.statusMessage.windowNotReadyShortcut", "The settings window is not ready; cannot record a shortcut"));
            return;
        }

        _editKind = EditKind.Command;
        _editId = command.Id;
        _editTitle = command.Title;
        _editAllowSpaceKey = command.AllowSpaceKey;
        UpdateBanner();
    }

    private void OnCommandKeyDown(KeyEventArgs e)
    {
        if (_disposed || _editKind != EditKind.Command)
            return;

        e.Handled = true;
        if (_pendingPortable is not null)
        {
            if (e.Key == Key.Escape)
                CancelEditing();
            return;
        }

        if (e.Key == Key.Escape && e.Modifiers == ModifierKeys.None)
        {
            CancelEditing();
            return;
        }

        if (e.Key == Key.None || e.IsRepeat)
            return;

        var portable = new KeySequence(new KeyGesture(e.Key, e.Modifiers)).ToString();
        if (!InputBindingService.TryValidateCommandShortcut(portable, out var canonical, out var error, _editAllowSpaceKey))
        {
            SetStatus(error);
            return;
        }

        var conflicts = _service.CheckCommandConflicts(_editId!, [canonical]);
        if (conflicts.Count > 0)
        {
            BeginConfirmation([canonical], conflicts);
            return;
        }

        ApplyCommandBinding([canonical]);
    }

    // ── Interaction editor ────────────────────────────────────────────

    private void StartEditingInteraction(InteractionBindingInfo interaction)
    {
        if (_disposed)
            return;

        CancelEditing(refresh: false);
        if (_root.FindVisualRoot() is not Window)
        {
            SetStatus(I18n.T("keybindings.statusMessage.windowNotReadyInteraction", "The settings window is not ready; cannot edit the interaction"));
            return;
        }

        _editKind = EditKind.Interaction;
        _editId = interaction.ActionId;
        _editTitle = interaction.Title;
        InitializeEditor(interaction);
        UpdateBanner();
    }

    private void InitializeEditor(InteractionBindingInfo interaction)
    {
        _recordingInteractionKey = false;
        _pendingPortable = null;
        _pendingValues = null;
        _editorModifiers = ModifierKeys.None;
        _editorKey = Key.None;
        _editorMouseTrigger = null;

        var initial = interaction.ConfiguredGestures.FirstOrDefault() ?? interaction.DefaultGestures.FirstOrDefault();
        if (initial is not null && InteractionGesture.TryParse(initial, out var gesture))
        {
            _editorModifiers = gesture.ResolvedModifiers;
            _editorKey = gesture.HoldKey;
            _editorMouseTrigger = gesture.HasPointerTrigger ? gesture.Trigger : null;
        }

        _syncingEditor = true;
        _ctrlCheck.IsChecked = (_editorModifiers & ModifierKeys.Control) != 0;
        _altCheck.IsChecked = (_editorModifiers & ModifierKeys.Alt) != 0;
        _shiftCheck.IsChecked = (_editorModifiers & ModifierKeys.Shift) != 0;
        _metaCheck.IsChecked = (_editorModifiers & ModifierKeys.Meta) != 0;
        _mouseCombo.SelectedIndex = _editorMouseTrigger switch
        {
            InteractionTrigger.Wheel => 1,
            InteractionTrigger.LeftButton => 2,
            InteractionTrigger.RightButton => 3,
            InteractionTrigger.MiddleButton => 4,
            _ => 0,
        };
        _syncingEditor = false;
    }

    private void OnEditorModifierChanged(ModifierKeys modifier, bool isChecked)
    {
        if (_syncingEditor || _disposed || _editKind != EditKind.Interaction)
            return;

        if (isChecked)
            _editorModifiers |= modifier;
        else
            _editorModifiers &= ~modifier;

        UpdateEditorVisuals();
    }

    private void OnEditorMouseChanged()
    {
        if (_syncingEditor || _disposed || _editKind != EditKind.Interaction)
            return;

        _editorMouseTrigger = _mouseCombo.SelectedIndex switch
        {
            1 => InteractionTrigger.Wheel,
            2 => InteractionTrigger.LeftButton,
            3 => InteractionTrigger.RightButton,
            4 => InteractionTrigger.MiddleButton,
            _ => null,
        };
        UpdateEditorVisuals();
    }

    private void BeginInteractionKeyCapture()
    {
        if (_disposed || _editKind != EditKind.Interaction || _pendingPortable is not null)
            return;

        if (!TryBeginKeyCapture(OnInteractionKeyDown))
        {
            SetStatus(I18n.T("keybindings.statusMessage.windowNotReadyKey", "The settings window is not ready; cannot record a key"));
            return;
        }

        _recordingInteractionKey = true;
        UpdateBanner();
    }

    private void OnInteractionKeyDown(KeyEventArgs e)
    {
        if (_disposed || _editKind != EditKind.Interaction || !_recordingInteractionKey)
            return;

        e.Handled = true;
        if (e.Key == Key.Escape && e.Modifiers == ModifierKeys.None)
        {
            StopInteractionKeyCapture();
            return;
        }

        if (e.Key == Key.None || e.IsRepeat)
            return;

        _editorKey = e.Key;
        _syncingEditor = true;
        // Keep modifiers already enabled by the user; add the ones held while recording the key.
        _editorModifiers |= e.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift | ModifierKeys.Meta);
        _ctrlCheck.IsChecked = (_editorModifiers & ModifierKeys.Control) != 0;
        _altCheck.IsChecked = (_editorModifiers & ModifierKeys.Alt) != 0;
        _shiftCheck.IsChecked = (_editorModifiers & ModifierKeys.Shift) != 0;
        _metaCheck.IsChecked = (_editorModifiers & ModifierKeys.Meta) != 0;
        _syncingEditor = false;

        StopInteractionKeyCapture();
    }

    private void StopInteractionKeyCapture()
    {
        _recordingInteractionKey = false;
        EndKeyCapture();
        UpdateBanner();
    }

    private void ClearEditorKey()
    {
        if (_editKind != EditKind.Interaction)
            return;

        _editorKey = Key.None;
        if (_recordingInteractionKey)
        {
            _recordingInteractionKey = false;
            EndKeyCapture();
            UpdateBanner();
            return;
        }

        UpdateEditorVisuals();
    }

    private bool TryBuildEditorGesture(out InteractionGesture gesture, out string error)
    {
        error = string.Empty;
        if (_editorMouseTrigger is { } trigger)
        {
            gesture = new InteractionGesture(_editorModifiers, _editorKey, trigger);
            return true;
        }

        if (_editorKey != Key.None)
        {
            gesture = new InteractionGesture(_editorModifiers, _editorKey, InteractionTrigger.KeyPress);
            return true;
        }

        if (_editorModifiers != ModifierKeys.None)
        {
            gesture = new InteractionGesture(_editorModifiers, Key.None, InteractionTrigger.Hold);
            return true;
        }

        gesture = default;
        error = I18n.T("keybindings.editor.errorEmpty", "Select at least one modifier, record a key, or choose a mouse action");
        return false;
    }

    private void UpdateEditorVisuals()
    {
        if (_editKind != EditKind.Interaction)
            return;

        _editorKeyText.Text = InteractionGesture.FormatKeyName(_editorKey);
        if (TryBuildEditorGesture(out var gesture, out _))
        {
            _editorPreview.Text = I18n.T("keybindings.editor.preview", "Preview: {0}", gesture.ToDisplayString());
            _editorHint.Text = DescribeGestureSemantics(gesture);
        }
        else
        {
            _editorPreview.Text = I18n.T("keybindings.editor.previewUnset", "Preview: Not set");
            _editorHint.Text = I18n.T("keybindings.editor.errorEmpty", "Select at least one modifier, record a key, or choose a mouse action");
        }
    }

    private static string DescribeGestureSemantics(InteractionGesture gesture)
    {
        if (gesture.Trigger == InteractionTrigger.KeyPress)
            return I18n.T("keybindings.semantics.keyPress", "Triggers when this key is pressed (modifiers may also be held)");
        if (gesture.HasPointerTrigger)
        {
            var trigger = gesture.Trigger switch
            {
                InteractionTrigger.Wheel => I18n.T("gesture.trigger.wheel", "Wheel"),
                InteractionTrigger.LeftButton => I18n.T("gesture.trigger.leftButton", "Left Button"),
                InteractionTrigger.RightButton => I18n.T("gesture.trigger.rightButton", "Right Button"),
                InteractionTrigger.MiddleButton => I18n.T("gesture.trigger.middleButton", "Middle Button"),
                _ => I18n.T("gesture.trigger.mouseAction", "mouse action"),
            };
            if (gesture.HoldKey != Key.None)
                return I18n.T("keybindings.semantics.pointerWithHoldKey", "Performs \"{0}\" while the listed modifiers and auxiliary key are held", trigger);
            if (gesture.ResolvedModifiers != ModifierKeys.None)
                return I18n.T("keybindings.semantics.pointerWithModifiers", "Performs \"{0}\" while the listed modifiers are held", trigger);
            return I18n.T("keybindings.semantics.pointerDirect", "Performs \"{0}\" with no keyboard condition", trigger);
        }

        return I18n.T("keybindings.semantics.hold", "Holds this state while the listed modifiers (and key) are pressed");
    }

    private void ApplyInteractionEditor()
    {
        if (_disposed || _editKind != EditKind.Interaction || _pendingPortable is not null)
            return;

        if (!TryBuildEditorGesture(out var gesture, out var error))
        {
            SetStatus(error);
            return;
        }

        var portable = gesture.ToString();
        if (!InputBindingService.TryValidateInteractionGesture(portable, out var canonical, out error))
        {
            SetStatus(error);
            return;
        }

        var conflicts = _service.CheckInteractionConflicts(_editId!, [canonical]);
        if (conflicts.Count > 0)
        {
            BeginConfirmation([canonical], conflicts);
            return;
        }

        ApplyInteractionBinding([canonical]);
    }

    // ── Shared editing lifecycle ──────────────────────────────────────

    private bool TryBeginKeyCapture(Action<KeyEventArgs> handler)
    {
        if (_root.FindVisualRoot() is not Window window)
            return false;

        EndKeyCapture();
        _keyCaptureWindow = window;
        _keyCaptureHandler = handler;
        window.PreviewKeyDown += handler;
        return true;
    }

    private void EndKeyCapture()
    {
        if (_keyCaptureWindow is { } window && _keyCaptureHandler is { } handler)
            window.PreviewKeyDown -= handler;
        _keyCaptureWindow = null;
        _keyCaptureHandler = null;
    }

    private void UpdateBanner()
    {
        if (_editKind == EditKind.None)
        {
            _banner.IsVisible = false;
            return;
        }

        _banner.IsVisible = true;

        if (_pendingPortable is not null)
        {
            var conflictText = _pendingConflicts is { Count: > 0 }
                ? DescribeConflicts(_pendingConflicts)
                : I18n.T("keybindings.banner.existingBinding", "an existing binding");
            _bannerText.Text = I18n.T(
                "keybindings.banner.conflict",
                "\"{0}\" conflicts with {1}. Assign it anyway and override the lower-priority binding?",
                _editTitle,
                conflictText);
            _editorPanel.IsVisible = false;
            _applyButton.IsVisible = false;
            _confirmButton.IsVisible = true;
            _cancelButton.IsVisible = true;
            return;
        }

        if (_editKind == EditKind.Command)
        {
            _bannerText.Text = I18n.T(
                "keybindings.banner.recordingCommand",
                "Recording the shortcut for command \"{0}\": press a key combination (Esc to cancel)",
                _editTitle);
            _editorPanel.IsVisible = false;
            _applyButton.IsVisible = false;
            _confirmButton.IsVisible = false;
            _cancelButton.IsVisible = true;
            return;
        }

        _bannerText.Text = _recordingInteractionKey
            ? I18n.T("keybindings.banner.recordingKey", "Recording key: press a key (modifiers may also be held), Esc to cancel")
            : I18n.T(
                "keybindings.banner.editingInteraction",
                "Editing interaction \"{0}\": set the keyboard condition and mouse trigger separately",
                _editTitle);
        _editorPanel.IsVisible = true;
        _applyButton.IsVisible = true;
        _confirmButton.IsVisible = false;
        _cancelButton.IsVisible = true;
        UpdateEditorVisuals();
    }

    private void BeginConfirmation(List<string> values, IReadOnlyList<string> conflictIds)
    {
        _pendingPortable = values[0];
        _pendingValues = values;
        _pendingConflicts = conflictIds;
        _recordingInteractionKey = false;
        EndKeyCapture();
        UpdateBanner();
    }

    private string DescribeConflicts(IReadOnlyList<string> ids)
    {
        var commandTitles = _service.GetCommandBindings().ToDictionary(c => c.Id, c => c.Title, StringComparer.Ordinal);
        var interactionTitles = _service.GetInteractionBindings().ToDictionary(i => i.ActionId, i => i.Title, StringComparer.Ordinal);
        return string.Join(I18n.T("common.listSeparator", ", "), ids.Select(id =>
        {
            if (commandTitles.TryGetValue(id, out var commandTitle))
                return I18n.T("keybindings.conflict.item", "\"{0}\"", commandTitle);
            if (interactionTitles.TryGetValue(id, out var interactionTitle))
                return I18n.T("keybindings.conflict.item", "\"{0}\"", interactionTitle);
            return I18n.T("keybindings.conflict.item", "\"{0}\"", id);
        }));
    }

    private void ConfirmPending()
    {
        if (_pendingValues is not { } values || _editKind == EditKind.None)
            return;

        if (_editKind == EditKind.Command)
            ApplyCommandBinding(values);
        else
            ApplyInteractionBinding(values);
    }

    private void ApplyCommandBinding(List<string> values)
    {
        var id = _editId;
        EndEditing();
        try
        {
            _service.SetCommandBinding(id!, values);
            SetStatus(I18n.T("keybindings.statusMessage.commandUpdated", "Shortcut updated and applied immediately"));
        }
        catch (Exception ex)
        {
            _log?.Warn($"Failed to apply command shortcut for '{id}': {ex.Message}");
            SetStatus(ex.Message);
        }

        RefreshRows();
    }

    private void ApplyInteractionBinding(List<string> values)
    {
        var id = _editId;
        EndEditing();
        try
        {
            _service.SetInteractionBinding(id!, values);
            SetStatus(I18n.T("keybindings.statusMessage.interactionUpdated", "Interaction gesture updated and applied immediately"));
        }
        catch (Exception ex)
        {
            _log?.Warn($"Failed to apply interaction gesture for '{id}': {ex.Message}");
            SetStatus(ex.Message);
        }

        RefreshRows();
    }

    private void EndEditing()
    {
        EndKeyCapture();
        _recordingInteractionKey = false;
        _editKind = EditKind.None;
        _editId = null;
        _editTitle = null;
        _editAllowSpaceKey = false;
        _pendingPortable = null;
        _pendingValues = null;
        _pendingConflicts = null;
        _banner.IsVisible = false;
        _editorPanel.IsVisible = false;
    }

    private void CancelEditing(bool refresh = true)
    {
        if (_editKind == EditKind.None && _keyCaptureWindow is null)
            return;

        EndEditing();
        if (refresh)
            RefreshRows();
    }

    private void SetStatus(string message) => _status.Text = message;

    protected override void OnDispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        EndEditing();
        _service.Changed -= OnServiceChanged;
        _search.TextChanged -= OnSearchChanged;
        _filter.SelectionChanged -= OnFilterChanged;
        _root.Dispose();
        base.OnDispose();
    }
}
