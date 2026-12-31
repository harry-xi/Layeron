using System.Globalization;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.MewDock;
using Aprillz.MewUI.Rendering;
using Layeron.App.Controls;
using Layeron.App.Import;
using Layeron.App.Input;
using Layeron.App.Settings;
using Layeron.App.Tools;
using Layeron.App.Tools.Editing;
using Layeron.App.ViewModels;
using Layeron.Contracts;
using Layeron.Contracts.UI;
using Layeron.Core;
using Layeron.Core.Masks;
using Layeron.Localization;
using Layeron.Plugin;
using Layeron.Storage.Sqlite;

namespace Layeron.App;

public sealed class MainWindow : ILayoutPresetHost
{
    private static readonly string[] DefaultToolBarGroupOrder = ["primary", "workspace", "settings", "mask", "maskParams"];
    private readonly SessionService _sessionService;
    private readonly VolumeService _volumeService;
    private readonly MaskService _maskService;
    private readonly ISettingsService _settingsService;
    private readonly InputBindingService _inputBindings;
    private readonly WindowInputStateTracker _windowInputState;
    private readonly SliceViewerState _state;
    private readonly MaskEditingController _maskEditing;
    private readonly SliceToolHost _toolHost;
    private readonly PluginManager _plugins;
    private readonly IPluginLog _log;
    private readonly LocalizationService _localization;
    private readonly ISettingsSection<AppearanceSettings> _appearanceSection;
    private readonly ISettingsSection<ViewSettings> _viewSection;
    private readonly ISettingsSection<WorkspaceSettings> _workspaceSection;
    private readonly ISettingsSection<LanguageSettings> _languageSection;
    private readonly AppearanceApplier _appearanceApplier;
    private readonly ViewSettingsBinder _viewSettingsBinder;
    private readonly SettingsPageCatalog _settingsCatalog;
    private readonly DockingManager _docking;
    private readonly Dictionary<string, ToolBarGroup> _toolBarGroups = new(StringComparer.Ordinal);
    private readonly Dictionary<ToolBarGroup, string> _toolBarGroupIds = new();
    private readonly HashSet<string> _hiddenToolBarGroups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, UIElement> _paneContents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MenuItem> _toolBarMenuItems = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MenuItem> _paneMenuItems = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MenuItem> _layoutPresetMenuItems = new(StringComparer.Ordinal);
    private List<List<string>> _fullToolBarLayout = [];
    private Menu? _layoutsMenu;
    private MenuItem? _physicalMenuItem;
    private MenuItem? _curveMenuItem;
    private ToolBar _toolbar = null!;
    private StackPanel _infoPanel = null!;
    private bool _applyingDockLayout;
    private bool _applyingToolBarLayout;
    private int _menuCommandSequence;
    private LayoutPresetsWindow? _layoutWindow;
    private SettingsWindow? _settingsWindow;
    private ImportWizardWindow? _importWindow;
    private GrayscaleCurveView? _curveView;
    private MaskManagerView? _maskManagerView;
    private MaskToolBarView? _maskToolBar;
    private MaskParametersView? _maskParametersView;
    private GlobalGrowWindow? _globalGrowWindow;
    private GlobalGrowModel? _globalGrowModel;
    private ThresholdWindow? _thresholdWindow;
    private ThresholdModel? _thresholdModel;
    private SqliteProject? _project;
    private readonly SemaphoreSlim _projectOpenGate = new(1, 1);
    private DispatcherTimer? _autosaveTimer;
    private bool _saveInProgress;

    private readonly TextBlock _status = new() { Text = I18n.T("app.status.ready", "Ready"), FontSize = 12 };
    private readonly TextBlock _infoDetails = new() { Text = "", FontSize = 12 };
    private VolumeMetadata? _infoMetadataCache;
    private int _infoPluginCountCache = -1;
    private LocalizationService? _infoLocalizationCache;
    private string? _infoNoVolumeCache;
    private string? _infoSizeLine;
    private string? _infoTypeLine;
    private string? _infoSpacingLine;
    private string? _infoPluginsLine;
    private readonly TextBlock _interactionHint = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly ObservableValue<bool> _physicalOn = new(true);

    private readonly ObservableValue<bool> _curveOn = new(true);

    private readonly Command _openCommand;
    private readonly Command _saveCommand;
    private readonly Command _importCommand;
    private readonly Command _exitCommand;
    private readonly Command _physicalCommand;
    private readonly Command _curveCommand;
    private readonly Command _curveEditorCommand;
    private readonly Command _resetCommand;
    private readonly Command _fullscreenDocumentCommand;
    private readonly Command _maskManagerCommand;
    private readonly Command _undoCommand;
    private readonly Command _redoCommand;
    private readonly Command _globalGrowCommand;
    private readonly Command _thresholdCommand;
    private readonly Command _settingsCommand;
    private readonly Command _aboutCommand;

    private static readonly IconTemplate OpenIcon = AppIcons.OpenProject;
    private static readonly IconTemplate ImportIcon = AppIcons.Import;
    private static readonly IconTemplate PhysicalIcon = AppIcons.PhysicalMode;
    private static readonly IconTemplate CurveIcon = AppIcons.Curve;
    private static readonly IconTemplate CurveEditorIcon = AppIcons.CurveEditor;
    private static readonly IconTemplate ResetIcon = AppIcons.ResetViews;
    private static readonly IconTemplate ThemeIcon = AppIcons.Theme;
    private static readonly IconTemplate SettingsIcon = AppIcons.Settings;
    private static readonly IconTemplate ExitIcon = AppIcons.Exit;

    public MainWindow(
        SessionService sessionService,
        VolumeService volumeService,
        ISettingsService settingsService,
        InputBindingService inputBindings,
        SliceViewerState state,
        PluginManager plugins,
        IPluginLog log,
        LocalizationService? localization = null,
        MaskService? maskService = null,
        bool useCustomChrome = true)
    {
        _sessionService = sessionService;
        _volumeService = volumeService;
        _maskService = maskService ?? new MaskService();
        _settingsService = settingsService;
        _inputBindings = inputBindings;
        _state = state;
        _plugins = plugins;
        _log = log;
        _localization = localization ?? I18n.Current;
        _maskEditing = new MaskEditingController(_maskService);
        _toolHost = new SliceToolHost(_state, _volumeService, _maskEditing);
        RegisterBuiltinTools(_toolHost);

        Window = new LayeronWindow(useCustomChrome)
        {
            Title = I18n.T("app.title", "Layeron"),
            WindowSize = WindowSize.Resizable(1200, 800, minWidth: 900, minHeight: 600),
        };
        _windowInputState = new WindowInputStateTracker(Window);
        _inputBindings.AttachWindow(Window);

        _appearanceSection = _settingsService.GetSection<AppearanceSettings>(SettingsKeys.Host("appearance"));
        _appearanceApplier = new AppearanceApplier(_appearanceSection);
        _settingsCatalog = new SettingsPageCatalog(plugins, log);
        var appearanceId = SettingsKeys.Host("appearance");
        var appearanceDescriptor = SettingsSchema.Describe(typeof(AppearanceSettings), id: appearanceId);
        _settingsCatalog.AddBuiltin(new SettingsPageContribution
        {
            Id = appearanceId,
            Title = appearanceDescriptor.Title,
            Description = appearanceDescriptor.Description,
            Category = appearanceDescriptor.Category,
            Order = appearanceDescriptor.Order,
            Generated = new GeneratedSettingsPage(_appearanceSection, appearanceDescriptor),
        });

        var viewId = SettingsKeys.Host("view");
        _viewSection = _settingsService.GetSection<ViewSettings>(viewId);
        _viewSettingsBinder = new ViewSettingsBinder(_viewSection, _state);
        _physicalOn.Value = _state.PhysicalMode;
        _curveOn.Value = _state.CurveMode;
        _workspaceSection = _settingsService.GetSection<WorkspaceSettings>(SettingsKeys.Host("workspace"));
        var viewDescriptor = SettingsSchema.Describe(typeof(ViewSettings), id: viewId);
        _settingsCatalog.AddBuiltin(new SettingsPageContribution
        {
            Id = viewId,
            Title = viewDescriptor.Title,
            Description = viewDescriptor.Description,
            Category = viewDescriptor.Category,
            Order = viewDescriptor.Order,
            Generated = new GeneratedSettingsPage(_viewSection, viewDescriptor),
        });

        SliceInput.RegisterHostInteractions(_inputBindings);
        var keybindingId = InputKeys.Section;
        _settingsCatalog.AddBuiltin(new SettingsPageContribution
        {
            Id = keybindingId,
            Title = I18n.T("settings.keybindings.title", "Keyboard & Interaction"),
            Description = I18n.T(
                "settings.keybindings.description",
                "Configure application command shortcuts and interaction gestures for slice navigation; changes apply immediately and are saved automatically."),
            Category = I18n.T("category.general", "General"),
            Order = 2,
            ContentFactory = () => new KeybindingsSettingsPageView(_inputBindings, _log),
        });

        var languageId = SettingsKeys.Host(LanguageSettings.SectionId);
        _languageSection = _settingsService.GetSection<LanguageSettings>(languageId);
        _settingsCatalog.AddBuiltin(new SettingsPageContribution
        {
            Id = languageId,
            Title = I18n.T("settings.language.title", "Language"),
            Description = I18n.T(
                "settings.language.description",
                "Choose the display language. Language changes take effect after restarting Layeron."),
            Category = I18n.T("category.general", "General"),
            Order = 3,
            ContentFactory = () => new LanguageSettingsPageView(_languageSection, _localization, _log),
        });

        _openCommand = RegisterCommand(
            "file.open", I18n.T("command.file.open.title", "Open SQLite Project..."), OpenProjectDialog, OpenIcon,
            ["Primary+O"], I18n.T("command.file.open.description", "Open an existing Layeron SQLite project"),
            I18n.T("category.file", "File"), 10);
        _saveCommand = RegisterCommand(
            "file.save", I18n.T("command.file.save.title", "Save Project"), () => _ = SaveProjectAsync(),
            defaultKeys: ["Primary+S"],
            description: I18n.T("command.file.save.description", "Write pending mask edits to the project file"),
            category: I18n.T("category.file", "File"), order: 12);
        _importCommand = RegisterCommand(
            "file.importLegacy", I18n.T("command.file.importLegacy.title", "Import Legacy Project..."), OpenImportWizard, ImportIcon,
            description: I18n.T(
                "command.file.importLegacy.description",
                "Import a legacy split-file project (volume.b3d and .b3m masks) into a new Layeron SQLite project"),
            category: I18n.T("category.file", "File"), order: 15);
        _exitCommand = RegisterCommand(
            "file.exit", I18n.T("command.file.exit.title", "Exit"), () => Window.Close(), ExitIcon,
            description: I18n.T("command.file.exit.description", "Close Layeron"),
            category: I18n.T("category.file", "File"), order: 20);
        _physicalCommand = RegisterCommand(
            "view.physical", I18n.T("command.view.physical.title", "Physical Scale"), TogglePhysicalMode, PhysicalIcon,
            description: I18n.T("command.view.physical.description", "Toggle physical scale (off = pixel-isometric)"),
            category: I18n.T("category.view", "View"), order: 100);
        _curveCommand = RegisterCommand(
            "view.curve", I18n.T("command.view.curve.title", "Mapping Curve"), ToggleCurveMode, CurveIcon,
            description: I18n.T("command.view.curve.description", "Toggle mapping curve (off = linear)"),
            category: I18n.T("category.view", "View"), order: 110);
        _curveEditorCommand = RegisterCommand(
            "view.curveEditor", I18n.T("command.view.curveEditor.title", "Grayscale Mapping Curve..."), OpenCurveEditor, CurveEditorIcon,
            description: I18n.T(
                "command.view.curveEditor.description",
                "Open the grayscale mapping curve tool window to edit a monotonic mapping curve against the gray-level histogram"),
            category: I18n.T("category.view", "View"), order: 115);
        _resetCommand = RegisterCommand(
            "view.reset", I18n.T("command.view.reset.title", "Reset Views"), ResetViews, ResetIcon,
            ["Primary+0"],
            I18n.T(
                "command.view.reset.description",
                "Reset all three slice views to default zoom and pan, and restore closed slice panes"),
            I18n.T("category.view", "View"), 120);
        _fullscreenDocumentCommand = RegisterCommand(
            "view.fullscreenDocument", I18n.T("command.view.fullscreenDocument.title", "Fullscreen Document Pane"), ToggleFullscreenDocument,
            defaultKeys: ["Space"],
            description: I18n.T("command.view.fullscreenDocument.description", "Maximize or restore the current document pane"),
            category: I18n.T("category.view", "View"), order: 140, allowSpaceKey: true);
        _maskManagerCommand = RegisterCommand(
            "tools.masks", I18n.T("command.tools.masks.title", "Masks"), ShowMaskManagerPane,
            description: I18n.T("command.tools.masks.description", "Show the mask manager dock pane"),
            category: I18n.T("category.tools", "Tools"), order: 150);
        _undoCommand = RegisterCommand(
            "edit.undo", I18n.T("command.edit.undo.title", "Undo Mask Edit"), () => _ = UndoMaskEditAsync(),
            description: I18n.T("command.edit.undo.description", "Undo the last mask edit"),
            category: I18n.T("category.tools", "Tools"), order: 155);
        _redoCommand = RegisterCommand(
            "edit.redo", I18n.T("command.edit.redo.title", "Redo Mask Edit"), () => _ = RedoMaskEditAsync(),
            description: I18n.T("command.edit.redo.description", "Redo the last undone mask edit"),
            category: I18n.T("category.tools", "Tools"), order: 156);
        _globalGrowCommand = RegisterCommand(
            "tools.globalGrow", I18n.T("command.tools.globalGrow.title", "Global Region Grow..."), OpenGlobalGrowWindow,
            description: I18n.T("command.tools.globalGrow.description", "Open the multi-seed global region grow window"),
            category: I18n.T("category.tools", "Tools"), order: 160);
        _thresholdCommand = RegisterCommand(
            "tools.threshold", I18n.T("command.tools.threshold.title", "Threshold..."), OpenThresholdWindow,
            description: I18n.T("command.tools.threshold.description", "Open the threshold segmentation window"),
            category: I18n.T("category.tools", "Tools"), order: 165);
        _settingsCommand = RegisterCommand(
            "tools.settings", I18n.T("command.tools.settings.title", "Settings..."), OpenSettings, SettingsIcon,
            ["Primary+,"], I18n.T("command.tools.settings.description", "Open Settings"),
            I18n.T("category.tools", "Tools"), 200);
        _aboutCommand = RegisterCommand(
            "help.about", I18n.T("command.help.about.title", "About Layeron"), () =>
                _status.Text = I18n.T(
                    "app.about.message",
                    "Layeron v2 · MewUI + MewDock + MewVG minimal vertical slice"),
            description: I18n.T("command.help.about.description", "Show Layeron version information"),
            category: I18n.T("category.help", "Help"), order: 900);

        _inputBindings.Changed += OnInputBindingsChanged;
        _toolHost.StatusChanged += OnToolStatusChanged;
        _maskEditing.HistoryChanged += OnMaskHistoryChanged;
        _autosaveTimer = new DispatcherTimer(TimeSpan.FromMinutes(2));
        _autosaveTimer.Tick += OnAutoSaveTick;
        _autosaveTimer.Start();
        UpdateInteractionHint();
        Window.PreviewKeyDown += OnWindowPreviewKeyDown;

        _toolbar = BuildToolbar();
        _docking = BuildDock();
        RestoreOrResetDockLayout();
        _docking.Changed += OnDockLayoutChanged;
        var menuBar = BuildMenuBar();
        if (Window.UsesCustomChrome)
            Window.TitleBarLeft.Add(menuBar);
        RefreshWorkspaceMenus();

        _state.Changed += (_, _) =>
        {
            if (_physicalOn.Value != _state.PhysicalMode)
            {
                _physicalOn.Value = _state.PhysicalMode;
                if (_physicalMenuItem is not null)
                    _physicalMenuItem.IsChecked = _state.PhysicalMode;
            }

            if (_curveOn.Value != _state.CurveMode)
            {
                _curveOn.Value = _state.CurveMode;
                if (_curveMenuItem is not null)
                    _curveMenuItem.IsChecked = _state.CurveMode;
            }

            UpdateInfo();
        };
        _sessionService.Changed += OnSessionChanged;

        var statusBar = new Border
        {
            Child = _status,
            Padding = new Thickness(8, 4, 8, 4),
        };

        var body = new DockPanel();
        if (!Window.UsesCustomChrome)
        {
            DockPanel.SetDock(menuBar, Dock.Top);
            body.Add(menuBar);
        }
        DockPanel.SetDock(_toolbar, Dock.Top);
        DockPanel.SetDock(statusBar, Dock.Bottom);
        body.Add(_toolbar);
        body.Add(statusBar);
        body.Add(_docking);
        Window.SetBody(body);
        Window.Loaded += () =>
        {
            _appearanceApplier.Apply();
            foreach (var view in _sliceViews)
                view.RefreshView();
            UpdateInfo();
        };
        Window.Closed += () =>
        {
            _autosaveTimer?.Stop();
            if (_autosaveTimer is not null)
                _autosaveTimer.Tick -= OnAutoSaveTick;
            _autosaveTimer = null;
            CloseToolWindows();
            CloseProject();
            _toolHost.StatusChanged -= OnToolStatusChanged;
            _maskEditing.HistoryChanged -= OnMaskHistoryChanged;
            _maskToolBar?.Dispose();
            _maskToolBar = null;
            _maskParametersView?.Dispose();
            _maskParametersView = null;
            _toolHost.Dispose();
            _maskEditing.Dispose();
            _maskManagerView?.Dispose();
            _maskManagerView = null;
            _importWindow?.CloseFromOwner();
            _importWindow = null;
            _layoutWindow?.Close();
            _layoutWindow = null;
            _settingsWindow?.Close();
            _curveView?.Dispose();
            _curveView = null;
            _sessionService.Changed -= OnSessionChanged;
            Window.PreviewKeyDown -= OnWindowPreviewKeyDown;
            _inputBindings.Changed -= OnInputBindingsChanged;
            _docking.Changed -= OnDockLayoutChanged;
            _toolbar.GroupsReordered -= OnToolBarGroupsReordered;
            SaveDockLayout();
            SaveToolBarLayout();
            _windowInputState.Dispose();
            _settingsCatalog.Dispose();
            _appearanceApplier.Dispose();
            _viewSettingsBinder.Dispose();
            _appearanceSection.Dispose();
            _viewSection.Dispose();
            _workspaceSection.Dispose();
            _languageSection.Dispose();
            try
            {
                _settingsService.Flush();
            }
            catch (Exception ex)
            {
                _log.Warn($"Failed to flush settings on exit: {ex.Message}");
            }
        };
    }

    public LayeronWindow Window { get; }

    public SliceViewerState State => _state;

    public MaskEditingController MaskEditing => _maskEditing;

    public SliceToolHost ToolHost => _toolHost;

    /// <summary>Displays a user-facing message in the status bar, marshalling to the UI thread when needed.</summary>
    public void ShowStatusMessage(string message)
    {
        if (string.IsNullOrEmpty(message))
            return;
        var dispatcher = Application.IsRunning ? Application.Current.Dispatcher : null;
        if (dispatcher is null || dispatcher.IsOnUIThread)
        {
            _status.Text = message;
            return;
        }
        dispatcher.BeginInvoke(() => _status.Text = message);
    }

    public GlobalGrowModel? GlobalGrowModel => _globalGrowModel;

    public ThresholdModel? ThresholdModel => _thresholdModel;

    public GlobalGrowWindow? GlobalGrowWindow => _globalGrowWindow;

    public ThresholdWindow? ThresholdWindow => _thresholdWindow;

    private static void RegisterBuiltinTools(SliceToolHost host)
    {
        host.RegisterTool(new BrushTool());
        host.RegisterTool(new EraserTool());
        host.RegisterTool(new LassoTool());
        host.RegisterTool(new PolygonTool());
        host.RegisterTool(new RectangleTool());
        host.RegisterTool(new EllipseTool());
        host.RegisterTool(new MagneticLassoTool());
        host.RegisterTool(new MaskRegionGrowTool());
        host.RegisterTool(new LocalRegionGrowTool());
        host.RegisterTool(new GlobalGrowTool());
    }

    private void OnToolStatusChanged(object? sender, EventArgs e)
    {
        if (_toolHost.BusyStatus is { Length: > 0 } status)
            _status.Text = status;
    }

    private void OnMaskHistoryChanged(object? sender, EventArgs e)
    {
        _maskToolBar?.Refresh();
    }

    private async Task UndoMaskEditAsync()
    {
        try
        {
            await _maskEditing.UndoAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _log.Error($"Failed to undo mask edit: {ex.Message}", ex);
        }
    }

    private async Task RedoMaskEditAsync()
    {
        try
        {
            await _maskEditing.RedoAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _log.Error($"Failed to redo mask edit: {ex.Message}", ex);
        }
    }

    private Command RegisterCommand(
        string id,
        string text,
        Action action,
        IconTemplate? icon = null,
        IReadOnlyList<string>? defaultKeys = null,
        string? description = null,
        string category = "",
        int order = 100,
        bool allowSpaceKey = false) =>
        _inputBindings.RegisterHostCommand(new HostCommandDefinition(
            $"layeron.{id}",
            text,
            category,
            order,
            action,
            defaultKeys,
            description,
            Icon: icon,
            AllowSpaceKey: allowSpaceKey));

    private Command RegisterTransientCommand(string id, string text, Action action)
    {
        var command = new Command($"layeron.{id}", text);
        Window.Commands.Register(command, action);
        return command;
    }

    private void OnInputBindingsChanged() => UpdateInteractionHint();

    private void UpdateInteractionHint()
    {
        _interactionHint.Text = string.Join("\n", SliceInput.BuildHintLines(_inputBindings));
    }

    private void OnWindowPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Handled || e.Key == Key.None)
            return;

        // Key-press interactions belong to the slice view under the pointer, or to the focused one
        // when the pointer is elsewhere. This lets PageUp/PageDown step the intended view without
        // stealing keys while the pointer is over other parts of the window.
        SliceViewControl? target = null;
        foreach (var view in _sliceViews)
        {
            if (view.IsPointerInside)
            {
                target = view;
                break;
            }
        }

        if (target is null)
        {
            foreach (var view in _sliceViews)
            {
                if (view.IsFocused)
                {
                    target = view;
                    break;
                }
            }
        }

        if (target is not null && target.TryHandleKeyDown(e))
            e.Handled = true;
    }

    private MenuBar BuildMenuBar()
    {
        var fileMenu = new Menu()
            .Item(_openCommand)
            .Item(_saveCommand)
            .Item(_importCommand)
            .Separator()
            .Item(_exitCommand);

        _physicalMenuItem = new MenuItem(_physicalCommand)
        {
            IsCheckable = true,
            IsChecked = _state.PhysicalMode,
        };
        _curveMenuItem = new MenuItem(_curveCommand)
        {
            IsCheckable = true,
            IsChecked = _state.CurveMode,
        };

        var viewMenu = new Menu();
        viewMenu.Items.Add(new MenuItem(_curveEditorCommand));
        viewMenu.Items.Add(MenuSeparator.Instance);
        viewMenu.Items.Add(_physicalMenuItem);
        viewMenu.Items.Add(_curveMenuItem);
        viewMenu.Items.Add(MenuSeparator.Instance);
        viewMenu.Items.Add(new MenuItem(I18n.T("app.menu.view.toolbars", "Toolbars"))
        {
            SubMenu = BuildToolBarsMenu(),
        });
        viewMenu.Items.Add(new MenuItem(I18n.T("app.menu.view.panels", "Dock Windows"))
        {
            SubMenu = BuildPanelsMenu(),
        });
        _layoutsMenu = new Menu();
        RebuildLayoutsMenu();
        viewMenu.Items.Add(new MenuItem(I18n.T("app.menu.view.layouts", "Layouts"))
        {
            SubMenu = _layoutsMenu,
        });
        viewMenu.Items.Add(MenuSeparator.Instance);
        viewMenu.Items.Add(new MenuItem(_resetCommand));
        viewMenu.Items.Add(new MenuItem(_fullscreenDocumentCommand));

        var toolsMenu = new Menu()
            .Item(_maskManagerCommand)
            .Item(_undoCommand)
            .Item(_redoCommand)
            .Separator()
            .Item(_globalGrowCommand)
            .Item(_thresholdCommand)
            .Separator()
            .Item(_settingsCommand);

        var helpMenu = new Menu()
            .Item(_aboutCommand);

        return new MenuBar
        {
            // Symmetric vertical inset so menu buttons share the title row's vertical center
            // with the window title and right-side window control glyphs.
            Padding = new Thickness(4, 4, 4, 4),
        }
        .Height(LayeronWindow.DefaultTitleBarHeight)
        .DrawBottomSeparator(false)
        .Background(Color.Transparent)
        .Items(
            new MenuItem(I18n.T("app.menu.file", "_File")).SubMenu(fileMenu),
            new MenuItem(I18n.T("app.menu.view", "_View")).SubMenu(viewMenu),
            new MenuItem(I18n.T("app.menu.tools", "_Tools")).SubMenu(toolsMenu),
            new MenuItem(I18n.T("app.menu.help", "_Help")).SubMenu(helpMenu));
    }

    private Menu BuildToolBarsMenu()
    {
        var menu = new Menu();
        var groups = new (string Id, string Title)[]
        {
            ("primary", I18n.T("app.toolbar.primary", "File and View")),
            ("workspace", I18n.T("app.toolbar.workspace", "Workspace")),
            ("settings", I18n.T("app.toolbar.settings", "Application")),
            ("mask", I18n.T("app.toolbar.mask", "Mask Editing")),
            ("maskParams", I18n.T("app.toolbar.maskParams", "Mask Tool Parameters")),
        };

        foreach (var (id, title) in groups)
        {
            var captured = id;
            var command = RegisterTransientCommand(
                $"view.toolbar.{id}",
                title,
                () => ToggleToolBarGroup(captured));
            var item = new MenuItem(title, command)
            {
                IsCheckable = true,
                IsChecked = !_hiddenToolBarGroups.Contains(id),
            };
            _toolBarMenuItems[id] = item;
            menu.Items.Add(item);
        }

        menu.Items.Add(MenuSeparator.Instance);
        var resetTitle = I18n.T("app.menu.view.toolbar.reset", "Reset Toolbar Layout");
        menu.Items.Add(new MenuItem(
            resetTitle,
            RegisterTransientCommand("view.toolbar.reset", resetTitle, ResetToolBarLayout)));
        return menu;
    }

    private Menu BuildPanelsMenu()
    {
        var menu = new Menu();

        void AddPane(string component, string title)
        {
            var captured = component;
            var item = new MenuItem(
                title,
                RegisterTransientCommand(
                    $"view.pane.{component}",
                    title,
                    () => ToggleDockPane(captured)))
            {
                IsCheckable = true,
            };
            _paneMenuItems[component] = item;
            menu.Items.Add(item);
        }

        AddPane("slice.axial", I18n.T("slice.tab.axial", "Axial"));
        AddPane("slice.coronal", I18n.T("slice.tab.coronal", "Coronal"));
        AddPane("slice.sagittal", I18n.T("slice.tab.sagittal", "Sagittal"));
        menu.Items.Add(MenuSeparator.Instance);
        AddPane("info.panel", I18n.T("app.pane.information", "Information"));
        AddPane("mask.manager", I18n.T("app.pane.maskManager", "Masks"));
        AddPane("curve.editor", I18n.T("app.pane.curveEditor", "Grayscale Mapping Curve"));
        return menu;
    }

    private void RebuildLayoutsMenu()
    {
        if (_layoutsMenu is null)
            return;

        _layoutsMenu.Items.Clear();
        _layoutPresetMenuItems.Clear();

        var presets = _workspaceSection.Value.LayoutPresets;
        if (presets.Count == 0)
        {
            _layoutsMenu.Items.Add(new MenuItem(I18n.T("app.menu.view.layouts.empty", "No Saved Layouts"))
            {
                IsEnabled = false,
            });
        }
        else
        {
            foreach (var preset in presets)
            {
                if (string.IsNullOrWhiteSpace(preset.Name))
                    continue;

                var name = preset.Name;
                var command = RegisterTransientCommand(
                    $"view.layout.apply.{++_menuCommandSequence}",
                    name,
                    () => ApplyLayoutPresetFromMenu(name));
                var item = new MenuItem(name, command)
                {
                    IsCheckable = true,
                    IsChecked = string.Equals(
                        _workspaceSection.Value.ActiveLayoutPreset,
                        name,
                        StringComparison.OrdinalIgnoreCase),
                };
                _layoutPresetMenuItems[name] = item;
                _layoutsMenu.Items.Add(item);
            }
        }

        _layoutsMenu.Items.Add(MenuSeparator.Instance);
        AddLayoutMenuCommand(
            "saveCurrent",
            I18n.T("app.menu.view.layouts.saveCurrent", "Save Current Layout..."),
            () => OpenLayoutPresetsWindow(focusNewLayout: true));
        AddLayoutMenuCommand(
            "manage",
            I18n.T("app.menu.view.layouts.manage", "Manage Layouts..."),
            () => OpenLayoutPresetsWindow(focusNewLayout: false));
        _layoutsMenu.Items.Add(MenuSeparator.Instance);
        AddLayoutMenuCommand(
            "resetWorkspace",
            I18n.T("app.menu.view.layouts.resetWorkspace", "Reset Workspace Layout"),
            ResetWorkspaceLayout);
    }

    private void AddLayoutMenuCommand(string id, string text, Action action)
    {
        var command = RegisterTransientCommand($"view.layout.{id}.{++_menuCommandSequence}", text, action);
        _layoutsMenu!.Items.Add(new MenuItem(text, command));
    }

    private void RefreshWorkspaceMenus()
    {
        foreach (var (id, item) in _toolBarMenuItems)
            item.IsChecked = !_hiddenToolBarGroups.Contains(id);
        foreach (var (component, item) in _paneMenuItems)
            item.IsChecked = IsDockPaneOpen(component);
        if (_physicalMenuItem is not null)
            _physicalMenuItem.IsChecked = _state.PhysicalMode;
        if (_curveMenuItem is not null)
            _curveMenuItem.IsChecked = _state.CurveMode;
        RefreshLayoutPresetChecks();
    }

    private void RefreshLayoutPresetChecks()
    {
        var active = _workspaceSection.Value.ActiveLayoutPreset;
        foreach (var (name, item) in _layoutPresetMenuItems)
        {
            item.IsChecked = string.Equals(active, name, StringComparison.OrdinalIgnoreCase);
        }
    }

    private ToolBar BuildToolbar()
    {
        // Command-backed entries use the toolbar's command tooltip (text + dynamic shortcut +
        // description) so remapping a shortcut is reflected without a second label source.
        var physicalToggle = new ToolBarToggleItem(_physicalCommand)
            .BindIsChecked(_physicalOn);
        var curveToggle = new ToolBarToggleItem(_curveCommand)
            .BindIsChecked(_curveOn);

        var themeMenu = BuildThemeMenu();
        var themeEntry = new ToolBarMenuItem
        {
            DropDownMenu = themeMenu,
            Icon = ThemeIcon,
            Text = "",
        }.ToolTip(I18n.T("app.theme.tooltip", "Theme colors and light/dark mode"));

        var openEntry = new ToolBarItem(_openCommand);
        var curveEditorEntry = new ToolBarItem(_curveEditorCommand);
        var resetEntry = new ToolBarItem(_resetCommand);
        var maskManagerEntry = new ToolBarItem(_maskManagerCommand);
        var settingsEntry = new ToolBarItem(_settingsCommand);

        var primaryGroup = new ToolBarGroup(
            openEntry,
            physicalToggle,
            curveToggle,
            curveEditorEntry);
        var workspaceGroup = new ToolBarGroup(
            resetEntry,
            maskManagerEntry);
        var settingsGroup = new ToolBarGroup(themeEntry, settingsEntry);
        _maskToolBar = new MaskToolBarView(
            _toolHost,
            _maskEditing,
            OpenThresholdWindow,
            OpenGlobalGrowWindow);
        _maskParametersView = new MaskParametersView(_toolHost);
        var maskGroup = new ToolBarGroup(new ToolBarHost(_maskToolBar));
        var maskParamsGroup = new ToolBarGroup(new ToolBarHost(_maskParametersView));

        RegisterToolBarGroup("primary", primaryGroup);
        RegisterToolBarGroup("workspace", workspaceGroup);
        RegisterToolBarGroup("settings", settingsGroup);
        RegisterToolBarGroup("mask", maskGroup);
        RegisterToolBarGroup("maskParams", maskParamsGroup);

        IReadOnlyList<IReadOnlyList<string>> defaults =
        [
            new List<string> { "primary", "workspace", "settings" },
            new List<string> { "mask" },
            new List<string> { "maskParams" },
        ];
        var saved = ToolBarLayoutCodec.Parse(_workspaceSection.Value.ToolBarLayout);
        var normalized = ToolBarLayoutCodec.Normalize(saved, defaults);
        _fullToolBarLayout = normalized.Select(band => new List<string>(band)).ToList();
        _hiddenToolBarGroups.Clear();
        foreach (var id in _workspaceSection.Value.HiddenToolBarGroups)
        {
            if (_toolBarGroups.ContainsKey(id))
                _hiddenToolBarGroups.Add(id);
        }

        var toolbar = new ToolBar
        {
            ItemPresentation = CommandPresentationMode.Icon,
            CanReorderGroups = true,
            Background = Color.Transparent,
            Margin = new Thickness(6, 0, 6, 0),
            Padding = new Thickness(4, 0, 4, 0),
        };
        ApplyFullToolBarBands(toolbar);
        toolbar.GroupsReordered += OnToolBarGroupsReordered;
        return toolbar;
    }

    private void RegisterToolBarGroup(string id, ToolBarGroup group)
    {
        _toolBarGroups[id] = group;
        _toolBarGroupIds[group] = id;
    }

    private void ApplyFullToolBarBands(ToolBar toolbar)
    {
        var bands = new List<ToolBarBand>();
        foreach (var bandIds in _fullToolBarLayout)
        {
            var groups = new List<ToolBarGroup>();
            foreach (var id in bandIds)
            {
                if (_hiddenToolBarGroups.Contains(id))
                    continue;
                if (_toolBarGroups.TryGetValue(id, out var group))
                    groups.Add(group);
            }

            if (groups.Count > 0)
                bands.Add(new ToolBarBand([.. groups]));
        }

        _applyingToolBarLayout = true;
        try
        {
            toolbar.Bands.Clear();
            foreach (var band in bands)
                toolbar.Bands.Add(band);
        }
        finally
        {
            _applyingToolBarLayout = false;
        }
    }

    private void OnToolBarGroupsReordered()
    {
        if (_applyingToolBarLayout)
            return;

        var visible = CaptureVisibleToolBarBands();
        var hidden = GetHiddenToolBarGroupList();
        if (visible.Count == 0)
        {
            if (hidden.Count > 0)
                visible.Add(hidden);
        }
        else if (hidden.Count > 0)
        {
            visible[^1].AddRange(hidden);
        }

        _fullToolBarLayout = visible;
        PersistToolBarState();
    }

    private List<List<string>> CaptureVisibleToolBarBands()
    {
        var bands = new List<List<string>>();
        foreach (var band in _toolbar.Bands)
        {
            var ids = new List<string>();
            foreach (var group in band.Groups)
            {
                if (_toolBarGroupIds.TryGetValue(group, out var id))
                    ids.Add(id);
            }

            if (ids.Count > 0)
                bands.Add(ids);
        }

        return bands;
    }

    private List<string> GetHiddenToolBarGroupList()
    {
        var hidden = new List<string>();
        foreach (var id in DefaultToolBarGroupOrder)
        {
            if (_hiddenToolBarGroups.Contains(id))
                hidden.Add(id);
        }

        return hidden;
    }

    private string SerializeFullToolBarLayout()
    {
        var bands = new List<IReadOnlyList<string>>(_fullToolBarLayout.Count);
        foreach (var band in _fullToolBarLayout)
            bands.Add(band);
        return ToolBarLayoutCodec.Serialize(bands);
    }

    private void SaveToolBarLayout()
    {
        if (_applyingToolBarLayout)
            return;

        PersistToolBarState();
    }

    private void PersistToolBarState()
    {
        var layout = SerializeFullToolBarLayout();
        var hidden = GetHiddenToolBarGroupList();
        var current = _workspaceSection.Value;
        if (string.Equals(current.ToolBarLayout, layout, StringComparison.Ordinal) &&
            current.HiddenToolBarGroups.SequenceEqual(hidden, StringComparer.Ordinal))
        {
            RefreshWorkspaceMenus();
            return;
        }

        _workspaceSection.Update(settings =>
        {
            settings.ToolBarLayout = layout;
            settings.HiddenToolBarGroups = hidden;
            settings.ActiveLayoutPreset = string.Empty;
        });
        RefreshWorkspaceMenus();
    }

    private void ToggleToolBarGroup(string id)
    {
        if (!_toolBarGroups.ContainsKey(id))
            return;

        if (!_hiddenToolBarGroups.Add(id))
            _hiddenToolBarGroups.Remove(id);
        ApplyFullToolBarBands(_toolbar);
        PersistToolBarState();
    }

    private void ResetToolBarLayout()
    {
        _fullToolBarLayout =
        [
            new List<string> { "primary", "workspace", "settings" },
            new List<string> { "mask" },
            new List<string> { "maskParams" },
        ];
        _hiddenToolBarGroups.Clear();
        ApplyFullToolBarBands(_toolbar);
        PersistToolBarState();
    }

    private Menu BuildThemeMenu()
    {
        Command ThemeCommand(string id, string text, Action action) =>
            RegisterTransientCommand(id, text, action);

        var modeMenu = new Menu()
            .Item(ThemeCommand("theme.system", I18n.T("app.theme.mode.system", "Follow system"), () =>
                _appearanceSection.Update(settings => settings.Mode = AppearanceMode.System)))
            .Item(ThemeCommand("theme.light", I18n.T("app.theme.mode.light", "Light"), () =>
                _appearanceSection.Update(settings => settings.Mode = AppearanceMode.Light)))
            .Item(ThemeCommand("theme.dark", I18n.T("app.theme.mode.dark", "Dark"), () =>
                _appearanceSection.Update(settings => settings.Mode = AppearanceMode.Dark)));

        var colors = new (AppearanceAccent Accent, string Name)[]
        {
            (AppearanceAccent.Blue, I18n.T("app.theme.accent.blue", "Blue")),
            (AppearanceAccent.Purple, I18n.T("app.theme.accent.purple", "Purple")),
            (AppearanceAccent.Pink, I18n.T("app.theme.accent.pink", "Pink")),
            (AppearanceAccent.Red, I18n.T("app.theme.accent.red", "Red")),
            (AppearanceAccent.Orange, I18n.T("app.theme.accent.orange", "Orange")),
            (AppearanceAccent.Yellow, I18n.T("app.theme.accent.yellow", "Yellow")),
            (AppearanceAccent.Green, I18n.T("app.theme.accent.green", "Green")),
            (AppearanceAccent.Mint, I18n.T("app.theme.accent.mint", "Mint")),
            (AppearanceAccent.Gray, I18n.T("app.theme.accent.gray", "Gray")),
        };

        var accentMenu = new Menu();
        foreach (var (accent, name) in colors)
        {
            var captured = accent;
            accentMenu.Item(ThemeCommand(
                $"theme.accent.{captured.ToString().ToLowerInvariant()}",
                name,
                () => _appearanceSection.Update(settings => settings.Accent = captured)));
        }

        return new Menu()
            .SubMenu(I18n.T("app.theme.modeMenu", "Theme Mode"), modeMenu)
            .SubMenu(I18n.T("app.theme.accentMenu", "Accent Color"), accentMenu)
            .Separator()
            .Item(ThemeCommand(
                "theme.appearance",
                I18n.T("app.theme.openAppearanceSettings", "Open Appearance Settings..."),
                OpenSettings));
    }

    public void OpenCurveEditor() => ShowCurveToolPane();

    public void ShowMaskManagerPane()
    {
        if (FindMaskManagerPane() is { } existing)
        {
            existing.Activate();
            return;
        }

        var pane = _docking.AddToolPane(
            I18n.T("app.pane.maskManager", "Masks"),
            GetOrCreateMaskManagerView(),
            DockEdge.Right,
            "mask.manager");
        pane.Activate();
    }

    private MaskManagerView GetOrCreateMaskManagerView() =>
        _maskManagerView ??= new MaskManagerView(_maskService, _log, _maskEditing);

    private GrayscaleCurveView GetOrCreateCurveView() =>
        _curveView ??= new GrayscaleCurveView(_state, _volumeService, _log);

    private DockPane? FindMaskManagerPane() =>
        _docking.Panes.FirstOrDefault(pane => string.Equals(pane.Component, "mask.manager", StringComparison.Ordinal));

    private DockPane? FindCurvePane() =>
        _docking.Panes.FirstOrDefault(pane => string.Equals(pane.Component, "curve.editor", StringComparison.Ordinal));

    private void ShowCurveToolPane()
    {
        if (FindCurvePane() is { } existing)
        {
            existing.Activate();
            return;
        }

        var pane = _docking.AddToolPane(
            I18n.T("app.pane.curveEditor", "Grayscale Mapping Curve"),
            GetOrCreateCurveView(),
            DockEdge.Right,
            "curve.editor");
        pane.Activate();
    }

    private void ShowInformationPane()
    {
        if (FindPane("info.panel") is { } existing)
        {
            existing.Activate();
            return;
        }

        var pane = _docking.AddToolPane(
            I18n.T("app.pane.information", "Information"),
            _infoPanel,
            DockEdge.Right,
            "info.panel");
        pane.Activate();
    }

    private void ShowSlicePane(SliceOrientation orientation)
    {
        var (component, title) = orientation switch
        {
            SliceOrientation.Axial => ("slice.axial", I18n.T("slice.tab.axial", "Axial")),
            SliceOrientation.Coronal => ("slice.coronal", I18n.T("slice.tab.coronal", "Coronal")),
            _ => ("slice.sagittal", I18n.T("slice.tab.sagittal", "Sagittal")),
        };

        if (FindDocumentPane(component) is { } existing)
        {
            existing.Activate();
            return;
        }

        if (!_paneContents.TryGetValue(component, out var content))
            return;

        var pane = _docking.AddDocumentPane(title, content, component);
        pane.Activate();
    }

    private void ShowDockPane(string component)
    {
        switch (component)
        {
            case "slice.axial":
                ShowSlicePane(SliceOrientation.Axial);
                break;
            case "slice.coronal":
                ShowSlicePane(SliceOrientation.Coronal);
                break;
            case "slice.sagittal":
                ShowSlicePane(SliceOrientation.Sagittal);
                break;
            case "info.panel":
                ShowInformationPane();
                break;
            case "mask.manager":
                ShowMaskManagerPane();
                break;
            case "curve.editor":
                ShowCurveToolPane();
                break;
        }
    }

    private void ToggleDockPane(string component)
    {
        var existing = FindPane(component) ?? FindDocumentPane(component);
        if (existing is not null)
        {
            existing.Close();
            RefreshWorkspaceMenus();
            return;
        }

        ShowDockPane(component);
        RefreshWorkspaceMenus();
    }

    public void OpenLayoutPresetsWindow(bool focusNewLayout = false)
    {
        if (_layoutWindow is { } existing)
        {
            existing.Activate();
            return;
        }

        var window = new LayoutPresetsWindow(this, Window, focusNewLayout);
        _layoutWindow = window;
        window.Closed += () =>
        {
            if (ReferenceEquals(_layoutWindow, window))
                _layoutWindow = null;
        };
        window.Show(Window);
    }

    public void OpenImportWizard()
    {
        if (_importWindow is { } existing)
        {
            existing.Activate();
            return;
        }

        var window = new ImportWizardWindow(Window, path => OpenProjectAsync(path), _log);
        _importWindow = window;
        window.Closed += () =>
        {
            if (ReferenceEquals(_importWindow, window))
                _importWindow = null;
        };
        window.Show(Window);
    }

    public void OpenSettings()
    {
        if (_settingsWindow is { } existing)
        {
            existing.Activate();
            return;
        }

        var window = new SettingsWindow(_settingsCatalog, Window, _log);
        _settingsWindow = window;
        window.Closed += () =>
        {
            if (ReferenceEquals(_settingsWindow, window))
                _settingsWindow = null;
        };
        window.Show(Window);
    }

    private void TogglePhysicalMode()
    {
        _physicalOn.Value = !_physicalOn.Value;
        _state.SetPhysicalMode(_physicalOn.Value);
    }

    private void ToggleCurveMode()
    {
        _curveOn.Value = !_curveOn.Value;
        _state.SetCurveMode(_curveOn.Value);
    }

    public IReadOnlyList<LayoutPresetSettings> GetLayoutPresets() =>
        [.. _workspaceSection.Value.LayoutPresets.Select(CloneLayoutPreset)];

    public string? ActiveLayoutPresetName => _workspaceSection.Value.ActiveLayoutPreset;

    public string? ApplyLayoutPreset(string name)
    {
        var preset = _workspaceSection.Value.LayoutPresets.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase));
        if (preset is null)
            return I18n.T("layoutManager.error.notFound", "Layout \u201c{0}\u201d was not found.", name);

        var snapshot = CloneLayoutPreset(preset);

        _applyingDockLayout = true;
        var dockApplied = false;
        try
        {
            _docking.LoadLayout(snapshot.DockLayout);
            SyncDockPaneTitles();
            dockApplied = true;
        }
        catch (Exception ex)
        {
            _log.Warn($"Failed to apply dock layout preset '{snapshot.Name}': {ex.Message}");
        }
        finally
        {
            _applyingDockLayout = false;
        }

        if (!dockApplied)
            ResetDockLayout(persist: false);

        ApplyFullToolBarPreset(snapshot);
        PersistAppliedWorkspacePreset(snapshot.Name);
        RefreshWorkspaceMenus();
        _status.Text = I18n.T("app.status.layoutApplied", "Applied layout: {0}", snapshot.Name);
        return null;
    }

    public string? SaveCurrentLayoutAsPreset(string name)
    {
        var error = ValidatePresetName(name, out var normalized);
        if (error is not null)
            return error;

        if (_workspaceSection.Value.LayoutPresets.Any(preset =>
                string.Equals(preset.Name, normalized, StringComparison.OrdinalIgnoreCase)))
        {
            return I18n.T("layoutManager.error.duplicate", "A layout named \u201c{0}\u201d already exists.", normalized);
        }

        var snapshot = CaptureCurrentLayoutPreset(normalized);
        _workspaceSection.Update(settings =>
        {
            settings.LayoutPresets.Add(snapshot);
            settings.DockLayout = snapshot.DockLayout;
            settings.ToolBarLayout = snapshot.ToolBarLayout;
            settings.HiddenToolBarGroups = [.. snapshot.HiddenToolBarGroups];
            settings.ActiveLayoutPreset = snapshot.Name;
        });
        RebuildLayoutsMenu();
        RefreshWorkspaceMenus();
        return null;
    }

    public string? UpdateLayoutPreset(string name)
    {
        var existing = _workspaceSection.Value.LayoutPresets.FirstOrDefault(preset =>
            string.Equals(preset.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
            return I18n.T("layoutManager.error.notFound", "Layout \u201c{0}\u201d was not found.", name);

        var snapshot = CaptureCurrentLayoutPreset(existing.Name);
        _workspaceSection.Update(settings =>
        {
            var target = settings.LayoutPresets.FirstOrDefault(preset =>
                string.Equals(preset.Name, existing.Name, StringComparison.OrdinalIgnoreCase));
            if (target is null)
                return;

            target.DockLayout = snapshot.DockLayout;
            target.ToolBarLayout = snapshot.ToolBarLayout;
            target.HiddenToolBarGroups = [.. snapshot.HiddenToolBarGroups];
            settings.DockLayout = snapshot.DockLayout;
            settings.ToolBarLayout = snapshot.ToolBarLayout;
            settings.HiddenToolBarGroups = [.. snapshot.HiddenToolBarGroups];
            settings.ActiveLayoutPreset = target.Name;
        });
        RefreshWorkspaceMenus();
        return null;
    }

    public string? RenameLayoutPreset(string oldName, string newName)
    {
        var error = ValidatePresetName(newName, out var normalized);
        if (error is not null)
            return error;

        var existing = _workspaceSection.Value.LayoutPresets.FirstOrDefault(preset =>
            string.Equals(preset.Name, oldName, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
            return I18n.T("layoutManager.error.notFound", "Layout \u201c{0}\u201d was not found.", oldName);

        if (string.Equals(existing.Name, normalized, StringComparison.Ordinal))
            return null;

        if (_workspaceSection.Value.LayoutPresets.Any(preset =>
                string.Equals(preset.Name, normalized, StringComparison.OrdinalIgnoreCase)))
        {
            return I18n.T("layoutManager.error.duplicate", "A layout named \u201c{0}\u201d already exists.", normalized);
        }

        _workspaceSection.Update(settings =>
        {
            var target = settings.LayoutPresets.FirstOrDefault(preset =>
                string.Equals(preset.Name, oldName, StringComparison.OrdinalIgnoreCase));
            if (target is null)
                return;

            target.Name = normalized;
            if (string.Equals(settings.ActiveLayoutPreset, oldName, StringComparison.OrdinalIgnoreCase))
                settings.ActiveLayoutPreset = normalized;
        });
        RebuildLayoutsMenu();
        RefreshWorkspaceMenus();
        return null;
    }

    public string? DeleteLayoutPreset(string name)
    {
        var existing = _workspaceSection.Value.LayoutPresets.FirstOrDefault(preset =>
            string.Equals(preset.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
            return I18n.T("layoutManager.error.notFound", "Layout \u201c{0}\u201d was not found.", name);

        _workspaceSection.Update(settings =>
        {
            var target = settings.LayoutPresets.FirstOrDefault(preset =>
                string.Equals(preset.Name, name, StringComparison.OrdinalIgnoreCase));
            if (target is not null)
                settings.LayoutPresets.Remove(target);
            if (string.Equals(settings.ActiveLayoutPreset, name, StringComparison.OrdinalIgnoreCase))
                settings.ActiveLayoutPreset = string.Empty;
        });
        RebuildLayoutsMenu();
        RefreshWorkspaceMenus();
        return null;
    }

    private void ApplyLayoutPresetFromMenu(string name)
    {
        var error = ApplyLayoutPreset(name);
        if (error is not null)
            _status.Text = error;
    }

    private void ResetWorkspaceLayout()
    {
        ResetDockLayout(persist: false);
        _fullToolBarLayout =
        [
            new List<string> { "primary", "workspace", "settings" },
            new List<string> { "mask" },
            new List<string> { "maskParams" },
        ];
        _hiddenToolBarGroups.Clear();
        ApplyFullToolBarBands(_toolbar);
        _workspaceSection.Update(settings =>
        {
            settings.DockLayout = _docking.SaveLayout();
            settings.ToolBarLayout = SerializeFullToolBarLayout();
            settings.HiddenToolBarGroups = GetHiddenToolBarGroupList();
            settings.ActiveLayoutPreset = string.Empty;
        });
        RefreshWorkspaceMenus();
        _status.Text = I18n.T("app.status.workspaceReset", "Workspace layout reset.");
    }

    private void ApplyFullToolBarPreset(LayoutPresetSettings preset)
    {
        IReadOnlyList<IReadOnlyList<string>> defaults =
        [
            new List<string> { "primary", "workspace", "settings" },
            new List<string> { "mask" },
            new List<string> { "maskParams" },
        ];
        var normalized = ToolBarLayoutCodec.Normalize(
            ToolBarLayoutCodec.Parse(preset.ToolBarLayout),
            defaults);
        _fullToolBarLayout = [.. normalized.Select(band => new List<string>(band))];
        _hiddenToolBarGroups.Clear();
        foreach (var id in preset.HiddenToolBarGroups)
        {
            if (_toolBarGroups.ContainsKey(id))
                _hiddenToolBarGroups.Add(id);
        }

        ApplyFullToolBarBands(_toolbar);
    }

    private void PersistAppliedWorkspacePreset(string activePresetName)
    {
        _workspaceSection.Update(settings =>
        {
            settings.DockLayout = _docking.SaveLayout();
            settings.ToolBarLayout = SerializeFullToolBarLayout();
            settings.HiddenToolBarGroups = GetHiddenToolBarGroupList();
            settings.ActiveLayoutPreset = activePresetName;
        });
    }

    private LayoutPresetSettings CaptureCurrentLayoutPreset(string name) => new()
    {
        Name = name,
        DockLayout = _docking.SaveLayout(),
        ToolBarLayout = SerializeFullToolBarLayout(),
        HiddenToolBarGroups = GetHiddenToolBarGroupList(),
    };

    private static LayoutPresetSettings CloneLayoutPreset(LayoutPresetSettings preset) => new()
    {
        Name = preset.Name,
        DockLayout = preset.DockLayout,
        ToolBarLayout = preset.ToolBarLayout,
        HiddenToolBarGroups = [.. preset.HiddenToolBarGroups],
    };

    private static string? ValidatePresetName(string? name, out string normalized)
    {
        normalized = (name ?? string.Empty).Trim();
        if (normalized.Length == 0)
            return I18n.T("layoutManager.error.nameRequired", "Enter a layout name.");
        if (normalized.Length > 80)
            return I18n.T("layoutManager.error.nameTooLong", "Layout names cannot be longer than 80 characters.");
        return null;
    }

    private void ResetViews()
    {
        // Reset also recovers the default workspace if the user closed any slice docs or the info
        // panel; the views themselves are reused, so only the dock layout needs rebuilding.
        if (NeedsDockLayoutReset())
            ResetDockLayout();

        foreach (var view in _sliceViews)
            view.ResetView();
    }

    private bool NeedsDockLayoutReset()
    {
        var components = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pane in _docking.DocumentPanes)
        {
            if (pane.Component is { } component)
                components.Add(component);
        }

        if (!components.Contains("slice.axial") ||
            !components.Contains("slice.coronal") ||
            !components.Contains("slice.sagittal"))
        {
            return true;
        }

        return !_docking.Panes.Any(pane => string.Equals(pane.Component, "info.panel", StringComparison.Ordinal)) ||
               !_docking.Panes.Any(pane => string.Equals(pane.Component, "mask.manager", StringComparison.Ordinal));
    }

    private void RestoreOrResetDockLayout()
    {
        var saved = _workspaceSection.Value.DockLayout;
        if (!string.IsNullOrWhiteSpace(saved))
        {
            _applyingDockLayout = true;
            try
            {
                _docking.LoadLayout(saved);
                SyncDockPaneTitles();
                return;
            }
            catch (Exception ex)
            {
                _log.Warn($"Failed to restore saved dock layout; using the default layout instead: {ex.Message}");
            }
            finally
            {
                _applyingDockLayout = false;
            }
        }

        ResetDockLayout(persist: false);
    }

    private void ResetDockLayout(bool persist = true)
    {
        var curveOpen = FindCurvePane() is not null;
        _applyingDockLayout = true;
        try
        {
            _docking.LoadLayout(BuildSliceLayoutJson());
            _docking.AddToolPane(
                I18n.T("app.pane.information", "Information"),
                _infoPanel,
                DockEdge.Right,
                "info.panel");
            ShowMaskManagerPane();
            if (curveOpen)
                ShowCurveToolPane();
        }
        finally
        {
            _applyingDockLayout = false;
        }

        if (persist)
            SaveDockLayout();
    }

    private void SyncDockPaneTitles()
    {
        if (FindPane("info.panel") is { } info)
            info.Title = I18n.T("app.pane.information", "Information");
        if (FindPane("mask.manager") is { } mask)
            mask.Title = I18n.T("app.pane.maskManager", "Masks");
        if (FindPane("curve.editor") is { } curve)
            curve.Title = I18n.T("app.pane.curveEditor", "Grayscale Mapping Curve");
        foreach (var pane in _docking.DocumentPanes)
        {
            pane.Title = pane.Component switch
            {
                "slice.axial" => I18n.T("slice.tab.axial", "Axial"),
                "slice.coronal" => I18n.T("slice.tab.coronal", "Coronal"),
                "slice.sagittal" => I18n.T("slice.tab.sagittal", "Sagittal"),
                _ => pane.Title,
            };
        }
    }

    private DockPane? FindPane(string component) =>
        _docking.Panes.FirstOrDefault(pane => string.Equals(pane.Component, component, StringComparison.Ordinal));

    private DockPane? FindDocumentPane(string component) =>
        _docking.DocumentPanes.FirstOrDefault(pane => string.Equals(pane.Component, component, StringComparison.Ordinal));

    private bool IsDockPaneOpen(string component) =>
        FindPane(component) is not null || FindDocumentPane(component) is not null;

    private void OnDockLayoutChanged(object? sender, EventArgs e) => SaveDockLayout();

    private void SaveDockLayout()
    {
        if (_applyingDockLayout)
            return;

        var layout = _docking.SaveLayout();
        if (string.Equals(_workspaceSection.Value.DockLayout, layout, StringComparison.Ordinal))
        {
            RefreshWorkspaceMenus();
            return;
        }

        _workspaceSection.Update(settings =>
        {
            settings.DockLayout = layout;
            settings.ActiveLayoutPreset = string.Empty;
        });
        RefreshWorkspaceMenus();
    }

    private void ToggleFullscreenDocument()
    {
        // The shortcut only works while the pointer is inside one of the slice document views.
        SliceViewControl? hovered = null;
        foreach (var view in _sliceViews)
        {
            if (view.IsPointerInside)
            {
                hovered = view;
                break;
            }
        }

        if (hovered is null)
            return;

        var groups = _docking.Groups;
        var maximized = groups.FirstOrDefault(group => group.IsDocument && group.IsMaximized);
        if (maximized is not null)
        {
            maximized.ToggleMaximize();
            return;
        }

        var component = hovered.Orientation switch
        {
            SliceOrientation.Axial => "slice.axial",
            SliceOrientation.Coronal => "slice.coronal",
            _ => "slice.sagittal",
        };
        var target = groups.FirstOrDefault(group =>
            group.IsDocument &&
            group.Panes.Any(pane => string.Equals(pane.Component, component, StringComparison.Ordinal)));

        target?.ToggleMaximize();
    }

    private readonly List<SliceViewControl> _sliceViews = [];

    private static string BuildSliceLayoutJson()
    {
        var axial = EscapeJson(I18n.T("slice.tab.axial", "Axial"));
        var coronal = EscapeJson(I18n.T("slice.tab.coronal", "Coronal"));
        var sagittal = EscapeJson(I18n.T("slice.tab.sagittal", "Sagittal"));
        return $$"""
        {
          "global": {},
          "borders": [
            { "location": "right", "enableAutoHide": true, "children": [] }
          ],
          "layout": {
            "type": "row",
            "children": [
              {
                "type": "tabset",
                "weight": 1,
                "children": [
                  { "type": "tab", "name": "{{axial}}", "component": "slice.axial" }
                ]
              },
              {
                "type": "tabset",
                "weight": 1,
                "children": [
                  { "type": "tab", "name": "{{coronal}}", "component": "slice.coronal" }
                ]
              },
              {
                "type": "tabset",
                "weight": 1,
                "children": [
                  { "type": "tab", "name": "{{sagittal}}", "component": "slice.sagittal" }
                ]
              }
            ]
          }
        }
        """;
    }

    private static string EscapeJson(string text) =>
        text.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);

    private DockingManager BuildDock()
    {
        // Views and their wrappers are created once and cached so a dock layout reload (for example
        // ResetViews after closing slice panes) re-hosts the same elements without duplicate handlers.
        var axial = CreateSliceView(SliceOrientation.Axial);
        var coronal = CreateSliceView(SliceOrientation.Coronal);
        var sagittal = CreateSliceView(SliceOrientation.Sagittal);
        _paneContents.Clear();
        _paneContents["slice.axial"] = WrapSlice(axial);
        _paneContents["slice.coronal"] = WrapSlice(coronal);
        _paneContents["slice.sagittal"] = WrapSlice(sagittal);

        var docking = new DockingManager
        {
            Margin = new Thickness(6),
            ContentFactory = ResolveDockPaneContent,
        };

        var infoPanel = new StackPanel { Orientation = Orientation.Vertical, Spacing = 8 };
        infoPanel.Add(new TextBlock
        {
            Text = I18n.T("app.info.interaction", "Interaction:"),
            FontSize = 13,
        });
        infoPanel.Add(_interactionHint);
        infoPanel.Add(_infoDetails);
        _infoPanel = infoPanel;

        return docking;
    }

    private UIElement ResolveDockPaneContent(DockPane pane)
    {
        if (pane.Component is { Length: > 0 } component)
        {
            if (_paneContents.TryGetValue(component, out var content))
                return content;
            if (string.Equals(component, "info.panel", StringComparison.Ordinal))
                return _infoPanel;
            if (string.Equals(component, "mask.manager", StringComparison.Ordinal))
                return GetOrCreateMaskManagerView();
            if (string.Equals(component, "curve.editor", StringComparison.Ordinal))
                return GetOrCreateCurveView();
        }

        return new TextBlock
        {
            Text = I18n.T("app.pane.unregistered", "Unregistered pane: {0}", pane.Component),
            FontSize = 12,
        };
    }

    private void OnSessionChanged(object? sender, SessionChangedEventArgs e)
    {
        UpdateTitle();
    }

    private SliceViewControl CreateSliceView(SliceOrientation orientation)
    {
        var view = new SliceViewControl(
            _state, orientation, _inputBindings, _windowInputState, _viewSection, _maskService, _toolHost, _log);
        _sliceViews.Add(view);
        return view;
    }

    private static UIElement WrapSlice(SliceViewControl view)
    {
        var info = new TextBlock
        {
            Text = view.Describe(),
            FontSize = 11,
            Margin = new Thickness(6, 2, 6, 2),
        };
        view.InfoChanged += text => info.Text = text;

        var panel = new DockPanel();
        DockPanel.SetDock(info, Dock.Bottom);
        panel.Add(info);
        panel.Add(view);
        return panel;
    }

    private void UpdateTitle()
    {
        var current = _sessionService.Current;
        Window.Title = current is null
            ? I18n.T("app.title", "Layeron")
            : I18n.T("app.windowTitle.withProject", "Layeron — {0}", current.Name);
    }

    private void UpdateInfo()
    {
        var localization = I18n.Current;
        var metadata = _state.Metadata;
        if (metadata is null)
        {
            if (_infoNoVolumeCache is null ||
                !ReferenceEquals(_infoLocalizationCache, localization))
            {
                _infoNoVolumeCache = I18n.T("app.info.noVolume", "No volume loaded.");
                _infoLocalizationCache = localization;
            }
            _infoDetails.Text = _infoNoVolumeCache;
            return;
        }

        var pluginCount = _plugins.Plugins.Count;
        if (_infoSizeLine is null ||
            !ReferenceEquals(_infoMetadataCache, metadata) ||
            _infoPluginCountCache != pluginCount ||
            !ReferenceEquals(_infoLocalizationCache, localization))
        {
            var unit = string.IsNullOrWhiteSpace(metadata.Unit) ? "px" : metadata.Unit;
            _infoSizeLine = I18n.T("app.info.size", "Size: {0} × {1} × {2}", metadata.Width, metadata.Height, metadata.Depth);
            _infoTypeLine = I18n.T("app.info.type", "Type: {0}", metadata.ElementType);
            _infoSpacingLine = I18n.T(
                "app.info.spacing",
                "Spacing: {0} / {1} / {2} {3}",
                metadata.Spacing.X.ToString("0.###", CultureInfo.InvariantCulture),
                metadata.Spacing.Y.ToString("0.###", CultureInfo.InvariantCulture),
                metadata.Spacing.Z.ToString("0.###", CultureInfo.InvariantCulture),
                unit);
            _infoPluginsLine = I18n.T("app.info.loadedPlugins", "Plugins loaded: {0}", pluginCount);
            _infoMetadataCache = metadata;
            _infoPluginCountCache = pluginCount;
            _infoLocalizationCache = localization;
        }

        // The crosshair line changes on every slice/crosshair move; the metadata lines above stay cached.
        var crosshairLine = I18n.T("app.info.crosshair", "Crosshair: ({0}, {1}, {2})", _state.X, _state.Y, _state.Z);
        _infoDetails.Text =
            $"{_infoSizeLine}\n{_infoTypeLine}\n{_infoSpacingLine}\n{crosshairLine}\n{_infoPluginsLine}";
    }

    private async void OpenProjectDialog()
    {
        var path = FileDialog.OpenFile(new OpenFileDialogOptions
        {
            Owner = Window,
            Title = I18n.T("app.dialog.openProject.title", "Open Layeron SQLite Project"),
            Filters =
            [
                new FileFilter(I18n.T("app.dialog.openProject.layeronFilter", "Layeron projects"), "*.layeron"),
                new FileFilter(I18n.T("app.dialog.openProject.sqliteFilter", "SQLite databases"), "*.sqlite", "*.db"),
                new FileFilter(I18n.T("app.dialog.openProject.allFilesFilter", "All files"), "*.*"),
            ],
            PreferNative = true,
        });

        if (path is not null)
            await OpenProjectAsync(path);
    }

    public async Task OpenProjectAsync(string path)
    {
        await _projectOpenGate.WaitAsync();
        SqliteProject? project = null;
        try
        {
            var fileName = Path.GetFileName(path);
            await RunOnUiAsync(() =>
                _status.Text = I18n.T("app.status.opening", "Opening {0}...", fileName));

            // Reading a multi-GiB volume must stay off the UI thread so the window keeps repainting.
            var loaded = await Task.Run(() =>
            {
                var opened = SqliteProject.OpenReadWrite(path);
                try
                {
                    var volume = opened.LoadVolume();
                    var metadata = opened.ReadVolumeMetadata();
                    return (Project: opened, Volume: volume, Metadata: metadata);
                }
                catch
                {
                    opened.Dispose();
                    throw;
                }
            });

            project = loaded.Project;
            await RunOnUiAsync(() =>
            {
                CloseProject();
                _volumeService.SetVolume(loaded.Volume, loaded.Metadata);
            });

            await _maskService.OpenAsync(project);

            await RunOnUiAsync(() =>
            {
                _project = project;
                _sessionService.Open(path);
                _status.Text = I18n.T("app.status.opened", "Opened {0}", fileName);
            });
            project = null;
        }
        catch (Exception ex)
        {
            project?.Dispose();
            await RunOnUiAsync(() =>
            {
                if (_project is null)
                {
                    _maskService.Close();
                    _volumeService.Clear();
                    if (_sessionService.Current is not null)
                        _sessionService.Close();
                }

                _status.Text = I18n.T("app.status.openFailed", "Open failed: {0}", ex.Message);
            });
        }
        finally
        {
            _projectOpenGate.Release();
        }
    }

    private Task RunOnUiAsync(Action action)
    {
        var dispatcher = Application.IsRunning ? Application.Current.Dispatcher : null;
        if (dispatcher is null || dispatcher.IsOnUIThread)
        {
            action();
            return Task.CompletedTask;
        }

        var completion = new TaskCompletionSource<object?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.BeginInvoke(() =>
        {
            try
            {
                action();
                completion.TrySetResult(null);
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        });
        return completion.Task;
    }

    public void OpenThresholdWindow()
    {
        if (_thresholdWindow is not null)
        {
            _thresholdWindow.Activate();
            return;
        }
        if (_state.Volume is not { } volume)
        {
            _status.Text = I18n.T("tools.status.noVolume", "Open a project with a volume first.");
            return;
        }

        _thresholdModel = new ThresholdModel(_toolHost, _maskEditing, volume);
        _thresholdWindow = new ThresholdWindow(Window, _thresholdModel);
        _thresholdWindow.Closed += () =>
        {
            _thresholdModel?.Dispose();
            _thresholdModel = null;
            _thresholdWindow = null;
        };
        _thresholdWindow.Show(Window);
    }

    public void OpenGlobalGrowWindow()
    {
        if (_globalGrowWindow is not null)
        {
            _toolHost.ActivateTool("layeron.tools.globalgrow");
            _globalGrowWindow.Activate();
            return;
        }
        if (_state.Volume is not { } volume)
        {
            _status.Text = I18n.T("tools.status.noVolume", "Open a project with a volume first.");
            return;
        }

        _globalGrowModel = new GlobalGrowModel(_toolHost, _maskEditing, volume);
        _globalGrowWindow = new GlobalGrowWindow(Window, _globalGrowModel);
        _globalGrowWindow.Closed += () =>
        {
            if (_toolHost.ActiveToolId == "layeron.tools.globalgrow")
                _toolHost.DeactivateTool();
            _globalGrowModel?.Dispose();
            _globalGrowModel = null;
            _globalGrowWindow = null;
        };
        _toolHost.ActivateTool("layeron.tools.globalgrow");
        _globalGrowWindow.Show(Window);
    }

    private void CloseToolWindows()
    {
        _globalGrowWindow?.Close();
        _globalGrowWindow = null;
        _thresholdWindow?.Close();
        _thresholdWindow = null;
        _globalGrowModel?.Dispose();
        _globalGrowModel = null;
        _thresholdModel?.Dispose();
        _thresholdModel = null;
        _toolHost.DeactivateTool();
    }

    private async void OnAutoSaveTick()
    {
        if (_project is null || _saveInProgress || !_maskService.HasDirtyBlocks)
            return;
        await SaveProjectAsync(auto: true).ConfigureAwait(true);
    }

    private async Task SaveProjectAsync(bool auto = false)
    {
        if (_project is null || _saveInProgress)
            return;
        _saveInProgress = true;
        try
        {
            if (!auto)
                _status.Text = I18n.T("app.status.saving", "Saving...");
            await _maskService.FlushSavesAsync().ConfigureAwait(true);
            _status.Text = auto
                ? I18n.T("app.status.autoSaved", "Auto-saved")
                : I18n.T("app.status.saved", "Saved");
        }
        catch (Exception ex)
        {
            _status.Text = I18n.T("app.status.saveFailed", "Save failed: {0}", ex.Message);
            _log.Error($"Failed to save project: {ex.Message}", ex);
        }
        finally
        {
            _saveInProgress = false;
        }
    }

    private void CloseProject()
    {
        CloseToolWindows();
        _toolHost.ResetSessionState();
        _maskEditing.ClearHistory();
        try
        {
            // Pending block writes are serialized and use the project store; let them finish before
            // the store is disposed so a close immediately after a stroke cannot lose the last edit.
            _maskService.FlushSavesAsync().GetAwaiter().GetResult();
            if (_project is not null)
            {
                try
                {
                    // Fold the WAL back into the main database so the closed .layeron file is
                    // self-contained without relying on leftover -wal/-shm files.
                    _project.Checkpoint();
                }
                catch (Exception ex)
                {
                    _log.Warn($"Failed to checkpoint project database on close: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"Failed to flush mask edits on project close: {ex.Message}");
        }
        _maskService.Close();
        _project?.Dispose();
        _project = null;
        _volumeService.Clear();
        if (_sessionService.Current is not null)
            _sessionService.Close();
    }
}
