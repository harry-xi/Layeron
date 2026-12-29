using System.Text.Json.Nodes;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Headless;
using Aprillz.MewUI.MewDock;
using Layeron.App;
using Layeron.App.Host;
using Layeron.App.Input;
using Layeron.App.Settings;
using Layeron.App.Tools.Editing;
using Layeron.App.ViewModels;
using Layeron.Contracts;
using Layeron.Contracts.UI;
using Layeron.Core;
using Layeron.Localization;
using Layeron.Plugin;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Layeron.App.Test;

/// <summary>
/// End-to-end persistence checks: a real MainWindow writes its dock layout, toolbar layout and
/// view option toggles into settings.json, and a fresh window restores them.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class WorkspacePersistenceHeadlessTests
{
    private static HeadlessSession _session = null!;

    [ClassInitialize]
    public static void StartSession(TestContext _)
    {
        if (OperatingSystem.IsWindows())
            GdiBackend.Register();
        else if (OperatingSystem.IsMacOS())
            MewVGMacOSBackend.Register();
        else
            MewVGX11Backend.Register();

        _session = HeadlessSession.Start(new HeadlessOptions
        {
            Rendering = HeadlessRendering.Offscreen,
            Dpi = 96,
        });
    }

    [ClassCleanup]
    public static void StopSession() => _session.Dispose();

    [TestMethod]
    public void Main_window_persists_and_restores_dock_toolbar_and_view_options()
    {
        var root = Path.Combine(Path.GetTempPath(), "layeron-workspace-headless-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var settingsPath = Path.Combine(root, "settings.json");

        try
        {
            using (var host = new AppHost(settingsPath))
            {
                var app = _session.Run(() => host.CreateWindow());
                _session.RunJobs();

                var docking = _session.Run(() => FindDescendant<DockingManager>(app.Window)!);
                Assert.IsNotNull(docking);
                Assert.IsNotNull(_session.Run(() =>
                    docking.Panes.FirstOrDefault(pane => pane.Component == "info.panel")));

                // Close a tool pane, open the curve editor and flip two view options.
                _session.Run(() => docking.Panes.Single(pane => pane.Component == "info.panel").Close());
                _session.Run(() => app.OpenCurveEditor());
                _session.Run(() => app.State.SetCurveMode(false));
                _session.Run(() => app.State.SetPhysicalMode(false));
                _session.RunJobs();

                host.CloseWindow();
            }

            var document = JsonNode.Parse(File.ReadAllText(settingsPath))!;
            var sections = (JsonObject)document["sections"]!;
            var workspace = (JsonObject)sections["app.workspace"]!;
            Assert.IsTrue(((string)workspace["dockLayout"]!).Contains("\"curve.editor\"", StringComparison.Ordinal));
            Assert.IsFalse(((string)workspace["dockLayout"]!).Contains("\"info.panel\"", StringComparison.Ordinal));
            var view = (JsonObject)sections["app.view"]!;
            Assert.IsFalse((bool)view["mappingCurveEnabled"]!);
            Assert.IsFalse((bool)view["physicalScaleEnabled"]!);

            // Seed a two-band toolbar layout for the next launch.
            var seededToolbar = ToolBarLayoutCodec.Serialize(
            [
                ["settings"],
                ["workspace", "primary"],
            ]);

            using (var host = new AppHost(settingsPath))
            {
                using (var workspaceSection = host.Settings.GetSection<WorkspaceSettings>(SettingsKeys.Host("workspace")))
                {
                    workspaceSection.Update(settings => settings.ToolBarLayout = seededToolbar);
                }

                var app = _session.Run(() => host.CreateWindow());
                _session.RunJobs();

                Assert.IsFalse(_session.Run(() => app.State.CurveMode));
                Assert.IsFalse(_session.Run(() => app.State.PhysicalMode));

                var docking = _session.Run(() => FindDescendant<DockingManager>(app.Window)!);
                Assert.IsNotNull(docking);
                var components = _session.Run(() => docking.DocumentPanes
                    .Select(pane => pane.Component)
                    .Concat(docking.Panes.Select(pane => pane.Component))
                    .Where(component => component is not null)
                    .ToHashSet(StringComparer.Ordinal));
                CollectionAssert.AreEquivalent(
                    new[] { "slice.axial", "slice.coronal", "slice.sagittal", "mask.manager", "curve.editor" },
                    components.ToArray());
                Assert.IsFalse(components.Contains("info.panel"));

                Assert.IsNotNull(_session.Run(() =>
                    FindDescendant<Layeron.App.Tools.GrayscaleCurveView>(app.Window)));

                var toolbar = _session.Run(() => FindDescendant<ToolBar>(app.Window)!);
                Assert.IsNotNull(toolbar);
                Assert.AreEqual(2, _session.Run(() => toolbar.Bands.Count));
                Assert.AreEqual(1, _session.Run(() => toolbar.Bands[0].Groups.Count));
                Assert.AreEqual(4, _session.Run(() => toolbar.Bands[1].Groups.Count));
                Assert.AreEqual(2, _session.Run(() => toolbar.Bands[0].Groups[0].Items.Count),
                    "settings group (theme menu + settings command) must be on the first band");
                CollectionAssert.AreEqual(
                    new[] { "workspace", "primary", "mask", "maskParams" },
                    _session.Run(() => toolbar.Bands[1].Groups
                        .Select(group => group.Items.Count == 1 && group.Items[0] is ToolBarHost
                            ? (group.Items[0] as ToolBarHost)!.Content is MaskParametersView ? "maskParams" : "mask"
                            : group.Items.Count == 2 ? "workspace" : "primary")
                        .ToArray()));

                host.CloseWindow();
            }
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    [TestMethod]
    public void View_menu_manages_toolbars_dock_windows_and_layout_presets()
    {
        var root = Path.Combine(Path.GetTempPath(), "layeron-viewmenu-headless-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var settingsPath = Path.Combine(root, "settings.json");

        try
        {
            using (var host = new AppHost(settingsPath))
            {
                var app = _session.Run(() => host.CreateWindow());
                _session.RunJobs();

                var menuBar = _session.Run(() => FindDescendant<MenuBar>(app.Window));
                Assert.IsNotNull(menuBar);
                var viewMenu = _session.Run(() => menuBar!.Items[1].SubMenu);
                Assert.IsNotNull(viewMenu);

                var toolbarsMenu = _session.Run(() => viewMenu!.Items
                    .OfType<MenuItem>()
                    .Single(item => item.Text == I18n.T("app.menu.view.toolbars", "Toolbars"))
                    .SubMenu);
                Assert.IsNotNull(toolbarsMenu);
                var workspaceGroupItem = _session.Run(() => toolbarsMenu!.Items
                    .OfType<MenuItem>()
                    .Single(item => item.Text == I18n.T("app.toolbar.workspace", "Workspace")));
                Assert.IsTrue(workspaceGroupItem.IsCheckable);
                Assert.IsTrue(workspaceGroupItem.IsChecked);

                ExecuteMenuCommand(app, workspaceGroupItem);
                Assert.IsFalse(workspaceGroupItem.IsChecked);
                var toolbar = _session.Run(() => FindDescendant<ToolBar>(app.Window)!);
                Assert.AreEqual(2, _session.Run(() => toolbar.Bands[0].Groups.Count));
                ExecuteMenuCommand(app, workspaceGroupItem);
                Assert.IsTrue(workspaceGroupItem.IsChecked);
                Assert.AreEqual(3, _session.Run(() => toolbar.Bands[0].Groups.Count));

                var panesMenu = _session.Run(() => viewMenu!.Items
                    .OfType<MenuItem>()
                    .Single(item => item.Text == I18n.T("app.menu.view.panels", "Dock Windows"))
                    .SubMenu);
                Assert.IsNotNull(panesMenu);
                var infoItem = _session.Run(() => panesMenu!.Items
                    .OfType<MenuItem>()
                    .Single(item => item.Text == I18n.T("app.pane.information", "Information")));
                Assert.IsTrue(infoItem.IsChecked);
                var docking = _session.Run(() => FindDescendant<DockingManager>(app.Window)!);

                ExecuteMenuCommand(app, infoItem);
                Assert.IsFalse(infoItem.IsChecked);
                Assert.IsFalse(_session.Run(() => docking.Panes.Any(pane => pane.Component == "info.panel")));
                ExecuteMenuCommand(app, infoItem);
                Assert.IsTrue(infoItem.IsChecked);
                Assert.IsTrue(_session.Run(() => docking.Panes.Any(pane => pane.Component == "info.panel")));

                var axialItem = _session.Run(() => panesMenu!.Items
                    .OfType<MenuItem>()
                    .Single(item => item.Text == I18n.T("slice.tab.axial", "Axial")));
                Assert.IsTrue(axialItem.IsChecked);
                ExecuteMenuCommand(app, axialItem);
                Assert.IsFalse(axialItem.IsChecked);
                Assert.IsFalse(_session.Run(() => docking.DocumentPanes.Any(pane => pane.Component == "slice.axial")));
                ExecuteMenuCommand(app, axialItem);
                Assert.IsTrue(axialItem.IsChecked);
                Assert.IsTrue(_session.Run(() => docking.DocumentPanes.Any(pane => pane.Component == "slice.axial")));

                // Preset management: validation, create, apply, rename, update and delete.
                Assert.IsNotNull(_session.Run(() => app.SaveCurrentLayoutAsPreset("   ")));
                Assert.IsNull(_session.Run(() => app.SaveCurrentLayoutAsPreset("Default")));
                Assert.IsNotNull(_session.Run(() => app.SaveCurrentLayoutAsPreset("Default")));
                Assert.AreEqual("Default", _session.Run(() => app.ActiveLayoutPresetName));

                var panes = _session.Run(() => docking.Panes.Single(pane => pane.Component == "mask.manager"));
                _session.Run(() => panes.Close());
                Assert.AreEqual(string.Empty, _session.Run(() => app.ActiveLayoutPresetName));
                Assert.IsNull(_session.Run(() => app.SaveCurrentLayoutAsPreset("No Masks")));
                Assert.AreEqual(2, _session.Run(() => app.GetLayoutPresets().Count));

                Assert.IsNull(_session.Run(() => app.ApplyLayoutPreset("Default")));
                Assert.AreEqual("Default", _session.Run(() => app.ActiveLayoutPresetName));
                Assert.IsTrue(_session.Run(() => docking.Panes.Any(pane => pane.Component == "mask.manager")));

                Assert.IsNull(_session.Run(() => app.RenameLayoutPreset("Default", "Baseline")));
                Assert.IsNotNull(_session.Run(() => app.RenameLayoutPreset("Baseline", "no masks")));
                Assert.IsNull(_session.Run(() => app.DeleteLayoutPreset("No Masks")));
                Assert.AreEqual(1, _session.Run(() => app.GetLayoutPresets().Count));
                Assert.AreEqual("Baseline", _session.Run(() => app.GetLayoutPresets().Single().Name));

                // Layout preset submenu reflects persisted presets and marks the active one.
                var layoutsItem = _session.Run(() => viewMenu!.Items
                    .OfType<MenuItem>()
                    .Single(item => item.Text == I18n.T("app.menu.view.layouts", "Layouts")));
                var presetItem = _session.Run(() => layoutsItem.SubMenu!.Items
                    .OfType<MenuItem>()
                    .Single(item => item.Text == "Baseline"));
                Assert.IsTrue(presetItem.IsChecked);
                ExecuteMenuCommand(app, presetItem);
                Assert.AreEqual("Baseline", _session.Run(() => app.ActiveLayoutPresetName));

                host.CloseWindow();
            }

            using (var host = new AppHost(settingsPath))
            {
                var app = _session.Run(() => host.CreateWindow());
                _session.RunJobs();
                Assert.AreEqual("Baseline", _session.Run(() => app.ActiveLayoutPresetName));
                Assert.AreEqual("Baseline", _session.Run(() => app.GetLayoutPresets().Single().Name));
                host.CloseWindow();
            }
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    [TestMethod]
    public void Main_window_can_disable_custom_chrome_on_any_platform()
    {
        var root = Path.Combine(Path.GetTempPath(), "layeron-chrome-headless-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var settingsPath = Path.Combine(root, "settings.json");

        try
        {
            using (var host = new AppHost(settingsPath))
            {
                var app = _session.Run(() => host.CreateWindow(useCustomChrome: false));
                _session.RunJobs();

                Assert.IsFalse(_session.Run(() => app.Window.UsesCustomChrome));
                Assert.AreEqual(0.0, _session.Run(() => app.Window.ExtendClientAreaTitleBarHeight));
                Assert.AreEqual(0, _session.Run(() => app.Window.TitleBarLeft.Children.Count));
                Assert.IsNotNull(_session.Run(() => FindDescendant<MenuBar>(app.Window)));
                host.CloseWindow();
            }
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static void ExecuteMenuCommand(MainWindow app, MenuItem item)
    {
        var command = _session.Run(() => item.Command);
        Assert.IsNotNull(command);
        _session.Run(() => app.Window.CommandRouter.ExecuteAsync(command).AsTask().GetAwaiter().GetResult());
        _session.RunJobs();
    }

    private static T? FindDescendant<T>(Element root)
        where T : Element
    {
        T? found = null;
        VisualTree.Visit(root, element =>
        {
            if (found is null && element is T typed)
                found = typed;
        });
        return found;
    }

    private sealed class AppHost : IDisposable
    {
        private readonly AppLog _log = new();
        private readonly SessionService _sessionService = new();
        private readonly PluginManager _plugins;
        private readonly InputBindingService _inputBindings;
        private readonly SliceViewerState _state;
        private bool _disposed;

        public AppHost(string settingsPath)
        {
            Settings = new SettingsService(settingsPath, warn: _log.Warn);
            VolumeService = new VolumeService();
            _state = new SliceViewerState(VolumeService);

            _plugins = new PluginManager(_log);
            _plugins.DefineRootContract<ISessionService>(_sessionService, displayName: "Session");
            _plugins.DefineRootContract<IVolumeService>(VolumeService, displayName: "Volume");
            _plugins.DefineRootContract<ISettingsService>(Settings, displayName: "Settings");
            _plugins.Points.DefinePoint<SettingsPageContribution>(
                displayName: "Settings pages",
                cardinality: ExtensionPointCardinality.Many);
            _plugins.Points.DefinePoint<CommandContribution>(
                displayName: "Commands",
                cardinality: ExtensionPointCardinality.Many);
            _plugins.Points.DefinePoint<InteractionBindingContribution>(
                displayName: "Interaction actions",
                cardinality: ExtensionPointCardinality.Many);
            _inputBindings = new InputBindingService(Settings, _plugins, _log);
            _plugins.DefineRootContract<IInputBindingsService>(_inputBindings, displayName: "Input");
        }

        public SettingsService Settings { get; }

        public VolumeService VolumeService { get; }

        public SliceViewerState State => _state;

        public MainWindow? App { get; private set; }

        public MainWindow CreateWindow(bool useCustomChrome = true)
        {
            App = new MainWindow(
                _sessionService, VolumeService, Settings, _inputBindings, _state, _plugins, _log,
                useCustomChrome: useCustomChrome);
            App.Window.Show();
            return App;
        }

        public void CloseWindow()
        {
            if (App is null)
                return;

            var app = App;
            try
            {
                _session.Run(() => app.Window.Close());
                _session.RunJobs();
            }
            catch (InvalidOperationException)
            {
            }

            App = null;
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            CloseWindow();
            _inputBindings.Dispose();
            _state.Dispose();
            _plugins.Dispose();
            Settings.Dispose();
        }
    }
}
