using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.MewDock;

Startup();

// --- Simulated plugin model ------------------------------------------------------------------------
// A plugin owns components (pane content factories). Reloading a plugin means: snapshot layout,
// remove its panes, update its definitions, then LoadLayout(snapshot) so ContentFactory rebuilds
// only the missing panes at their previous positions.
var plugins = new Dictionary<string, PluginDef>(StringComparer.Ordinal)
{
    ["prototype.slice"] = new PluginDef("切片插件", "prototype.slice", "1",
    [
        new PaneDef("slice.view", "切片视图", IsDocument: true, DockEdge.Left),
        new PaneDef("slice.tool", "工具选项", IsDocument: false, DockEdge.Right),
    ]),
    ["prototype.stats"] = MakeStatsPlugin(version: 1),
};

PluginDef MakeStatsPlugin(int version) => new("统计插件", "prototype.stats", version.ToString(),
[
    new PaneDef("stats.panel", "统计面板", IsDocument: false, DockEdge.Right),
]);

var activeComponents = new Dictionary<string, ActivePane>(StringComparer.Ordinal);
var loadedPlugins = new HashSet<string>(StringComparer.Ordinal);
var contentsByPlugin = new Dictionary<string, List<TrackedContent>>(StringComparer.Ordinal);
var createdCounts = new Dictionary<string, int>(StringComparer.Ordinal);
var lastCreated = new Dictionary<string, TrackedContent>(StringComparer.Ordinal);
var autoDisposedByDock = 0;
string? savedLayout = null;

var manager = new DockingManager().WithContentFactory(Factory);
var status = new TextBlock { Text = "", FontSize = 12 };

TrackedContent BuildPlaceholder(string pluginId, PaneDef pane)
{
    PluginDef plugin = plugins[pluginId];
    var content = new TrackedContent
    {
        Orientation = Orientation.Vertical,
        Spacing = 8,
    };
    content.Add(new TextBlock { Text = $"{pane.Title}（{plugin.Name} v{plugin.Version}）", FontSize = 16 });
    content.Add(new TextBlock { Text = $"component: {pane.Component}", FontSize = 12 });
    return content;
}

TrackedContent CreateContent(string component)
{
    ActivePane active = activeComponents[component];
    TrackedContent content = BuildPlaceholder(active.PluginId, active.Def);
    createdCounts[component] = createdCounts.GetValueOrDefault(component) + 1;
    lastCreated[component] = content;
    if (!contentsByPlugin.TryGetValue(active.PluginId, out List<TrackedContent>? list))
    {
        list = new List<TrackedContent>();
        contentsByPlugin[active.PluginId] = list;
    }
    list.Add(content);
    return content;
}

UIElement? Factory(DockPane pane)
{
    if (pane.Component is string key && activeComponents.ContainsKey(key))
    {
        return CreateContent(key);
    }

    // A saved layout can still mention a component whose plugin is not loaded.
    var missing = new StackPanel { Orientation = Orientation.Vertical, Spacing = 8 };
    missing.Add(new TextBlock { Text = $"插件未加载：{pane.Component ?? "(none)"}", FontSize = 15 });
    missing.Add(new TextBlock { Text = "该面板来自一个当前未激活的插件。", FontSize = 12 });
    return missing;
}

void RegisterPlugin(string id)
{
    PluginDef plugin = plugins[id];
    loadedPlugins.Add(id);
    foreach (PaneDef pane in plugin.Panes)
    {
        activeComponents[pane.Component] = new ActivePane(id, pane);
    }
}

void LoadPlugin(string id)
{
    if (!loadedPlugins.Add(id))
    {
        UpdateStatus();
        return;
    }

    PluginDef plugin = plugins[id];
    foreach (PaneDef pane in plugin.Panes)
    {
        activeComponents[pane.Component] = new ActivePane(id, pane);
        if (pane.IsDocument)
        {
            manager.AddDocumentPane(pane.Title, CreateContent(pane.Component), component: pane.Component);
        }
        else
        {
            manager.AddToolPane(pane.Title, CreateContent(pane.Component), pane.Edge, component: pane.Component);
        }
    }

    UpdateStatus();
}

void UnloadPlugin(string id)
{
    if (!loadedPlugins.Remove(id))
    {
        UpdateStatus();
        return;
    }

    PluginDef plugin = plugins[id];
    foreach (PaneDef pane in plugin.Panes)
    {
        activeComponents.Remove(pane.Component);
    }

    // Handles can be replaced by LoadLayout, so find panes by component each time.
    string[] keys = plugin.Panes.Select(pane => pane.Component).ToArray();
    foreach (DockPane pane in manager.Panes.Concat(manager.DocumentPanes)
                 .Where(p => p.Component is string key && keys.Contains(key))
                 .ToArray())
    {
        pane.Close();
    }

    // MewDock releases the content from its host but does not dispose it. The host must do that
    // before unloading a plugin's assembly context; assert that here (autoDisposedByDock stays 0).
    if (contentsByPlugin.TryGetValue(id, out List<TrackedContent>? contents))
    {
        foreach (TrackedContent content in contents)
        {
            if (content.Disposed)
            {
                autoDisposedByDock++;
            }
            else
            {
                content.Dispose();
            }
        }
        contents.Clear();
    }

    UpdateStatus();
}

void ReloadPlugin(string id, PluginDef newDef)
{
    // Snapshot the whole layout while the old plugin's panes are still in place.
    string snapshot = manager.SaveLayout();

    UnloadPlugin(id);

    plugins[id] = newDef;
    RegisterPlugin(id);

    // Restore: panes of other plugins keep their existing content (same tab id); the reloaded
    // plugin's panes are gone from the current model, so ContentFactory builds them again at
    // their old positions using the new definitions.
    manager.LoadLayout(snapshot);

    UpdateStatus();
}

void UpdateStatus()
{
    string active = loadedPlugins.Count == 0 ? "(无)" : string.Join(", ", loadedPlugins.Select(id => $"{id}:v{plugins[id].Version}"));
    status.Text = $"已加载: {active} | 面板数: {manager.Panes.Count + manager.DocumentPanes.Count}";
}

Button MakeButton(string text, Action onClick)
{
    var button = new Button().Content(text);
    button.Click += onClick;
    return button;
}

var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
toolbar.Add(MakeButton("加载切片插件", () => LoadPlugin("prototype.slice")));
toolbar.Add(MakeButton("加载统计插件", () => LoadPlugin("prototype.stats")));
toolbar.Add(MakeButton("卸载切片插件", () => UnloadPlugin("prototype.slice")));
toolbar.Add(MakeButton("卸载统计插件", () => UnloadPlugin("prototype.stats")));
toolbar.Add(MakeButton("热更新统计插件", () =>
{
    if (!loadedPlugins.Contains("prototype.stats"))
    {
        LoadPlugin("prototype.stats");
        return;
    }
    int next = int.Parse(plugins["prototype.stats"].Version) + 1;
    ReloadPlugin("prototype.stats", MakeStatsPlugin(next));
}));
toolbar.Add(MakeButton("保存布局", () =>
{
    savedLayout = manager.SaveLayout();
    status.Text = $"布局已保存 ({savedLayout.Length} 字符)";
}));
toolbar.Add(MakeButton("恢复布局", () =>
{
    if (savedLayout is not null)
    {
        manager.LoadLayout(savedLayout);
        UpdateStatus();
    }
}));

var layout = new DockPanel();
DockPanel.SetDock(toolbar, Dock.Top);
layout.Add(toolbar);

var infoBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
infoBar.Add(status);

var root = new DockPanel();
DockPanel.SetDock(toolbar, Dock.Top);
DockPanel.SetDock(infoBar, Dock.Bottom);
root.Add(toolbar);
root.Add(infoBar);
root.Add(manager);

var window = new Window
{
    Title = "MewDock 插件窗体原型（贡献面板 / 卸载 / 热更新 / 布局持久化）",
    WindowSize = WindowSize.Resizable(1200, 800, minWidth: 720, minHeight: 480),
    Content = root,
};

LoadPlugin("prototype.slice");
LoadPlugin("prototype.stats");

if (args.Contains("--selftest", StringComparer.OrdinalIgnoreCase))
{
    RunSelfTest();
    return;
}

Application.Run(window);

void RunSelfTest()
{
    int failures = 0;
    void Check(string name, bool ok)
    {
        Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {name}");
        if (!ok) failures++;
    }

    TrackedContent sliceBefore = lastCreated["slice.view"];
    TrackedContent statsV1 = lastCreated["stats.panel"];
    int sliceCreatesBefore = createdCounts["slice.view"];

    ReloadPlugin("prototype.stats", MakeStatsPlugin(2));

    TrackedContent sliceAfter = lastCreated["slice.view"];
    TrackedContent statsV2 = lastCreated["stats.panel"];

    Check("热更新后两个插件面板仍在", manager.Panes.Any(p => p.Component == "stats.panel")
        && manager.DocumentPanes.Any(p => p.Component == "slice.view"));
    Check("统计插件内容由 v1 重建为 v2",
        !ReferenceEquals(statsV1, statsV2)
        && createdCounts["stats.panel"] == 2
        && statsV2.Label.Contains("v2", StringComparison.Ordinal));
    Check("未重载插件的内容保持同一实例（未被 ContentFactory 重建）",
        ReferenceEquals(sliceBefore, sliceAfter) && createdCounts["slice.view"] == sliceCreatesBefore);
    Check("旧插件内容已由宿主释放", statsV1.Disposed);
    Check("MewDock 不会自动 Dispose 移出面板的内容", autoDisposedByDock == 0);
    Check("恢复后的布局仍包含统计面板与切片视图",
        manager.SaveLayout().Contains("\"stats.panel\"", StringComparison.Ordinal)
        && manager.SaveLayout().Contains("\"slice.view\"", StringComparison.Ordinal));

    Console.WriteLine(failures == 0 ? "SELFTEST RESULT: ALL PASS" : $"SELFTEST RESULT: {failures} FAILURE(S)");
    Environment.ExitCode = failures == 0 ? 0 : 1;
}

static void Startup()
{
    Win32Platform.Register();
    MewVGWin32Backend.Register();

    Application.DispatcherUnhandledException += e =>
    {
        Console.Error.WriteLine(e.Exception);
        e.Handled = true;
    };
}

internal sealed record PaneDef(
    string Component,
    string Title,
    bool IsDocument,
    DockEdge Edge);

internal sealed record PluginDef(string Name, string Id, string Version, PaneDef[] Panes);

internal sealed record ActivePane(string PluginId, PaneDef Def);

internal sealed class TrackedContent : StackPanel
{
    public bool Disposed { get; private set; }

    public string Label => Children.OfType<TextBlock>().FirstOrDefault()?.Text ?? "";

    protected override void OnDispose()
    {
        Disposed = true;
        base.OnDispose();
    }
}
