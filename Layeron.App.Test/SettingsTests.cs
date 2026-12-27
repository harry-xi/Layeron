using System.Text.Json.Nodes;
using Aprillz.MewUI.Controls;
using Layeron.App.Settings;
using Layeron.Contracts;
using Layeron.Contracts.UI;
using Layeron.Core;
using Layeron.Plugin;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Layeron.App.Test;

public enum AppTestMode
{
    Auto,
    Manual,
}

[SettingsPage("options", Title = ["生成页"], Description = ["生成页说明"], Category = ["插件"], Order = 20)]
public sealed class TestPluginSettings
{
    public bool Enabled { get; set; } = true;

    [Setting(Title = ["数量"], Minimum = 0, Maximum = 10)]
    public int Count { get; set; } = 2;

    public AppTestMode Mode { get; set; } = AppTestMode.Auto;
}

[SettingsPage("bad", Title = ["坏页"])]
public sealed class BadPluginSettings
{
    public List<int> Values { get; set; } = [];
}

internal sealed class TestPluginLog : IPluginLog
{
    public List<string> Infos { get; } = [];

    public List<string> Warnings { get; } = [];

    public List<string> Errors { get; } = [];

    public void Debug(string message)
    {
    }

    public void Info(string message) => Infos.Add(message);

    public void Warn(string message) => Warnings.Add(message);

    public void Error(string message, Exception? exception = null) => Errors.Add(message);
}

internal sealed class SettingsTestPlugin(IPluginContext context) : IPlugin
{
    public void Activate()
    {
        context.AddSettingsPage<TestPluginSettings>();
        context.AddSettingsPage(new SettingsPageContribution
        {
            Id = "custom",
            Title = "自定义页",
            Description = "自定义页说明",
            Category = "插件",
            Order = 21,
            ContentFactory = () => new TextBlock { Text = "custom" },
        });
    }
}

internal sealed class BadSettingsPlugin(IPluginContext context) : IPlugin
{
    public void Activate() => context.AddSettingsPage<BadPluginSettings>();
}

internal sealed class DuplicateSettingsPlugin(IPluginContext context) : IPlugin
{
    public void Activate()
    {
        context.AddSettingsPage(new SettingsPageContribution
        {
            Id = "duplicate",
            Title = "一",
            ContentFactory = () => new TextBlock(),
        });
        context.AddSettingsPage(new SettingsPageContribution
        {
            Id = "duplicate",
            Title = "二",
            ContentFactory = () => new TextBlock(),
        });
    }
}

[TestClass]
public sealed class SettingsTests
{
    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Root = Path.Combine(Path.GetTempPath(), "LayeronAppSettingsTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public string SettingsPath => Path.Combine(Root, "settings.json");

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private sealed class DisposableContent : UserControl
    {
        public int DisposeCalls { get; private set; }

        protected override void OnDispose()
        {
            DisposeCalls++;
            base.OnDispose();
        }
    }

    private sealed class ThrowingDisposeContent : UserControl
    {
        protected override void OnDispose() => throw new InvalidOperationException("dispose boom");
    }

    private sealed class FakeSection : ISettingsSection
    {
        private int _subscribers;

        public string Key => "plugin.test.options";

        public Type ValueType => typeof(TestPluginSettings);

        public object Value { get; } = new TestPluginSettings();

        public int Subscribers => _subscribers;

        public event EventHandler? Changed
        {
            add => _subscribers++;
            remove => _subscribers--;
        }

        public object? GetValue(string propertyName) => propertyName switch
        {
            nameof(TestPluginSettings.Enabled) => true,
            nameof(TestPluginSettings.Count) => 2,
            nameof(TestPluginSettings.Mode) => AppTestMode.Auto,
            _ => null,
        };

        public bool SetValue(string propertyName, object? value) => true;

        public void Reset()
        {
        }

        public void Dispose()
        {
        }
    }

    private static PluginDescriptor Descriptor(string id, Func<IPluginContext, IPlugin> factory) => new()
    {
        Id = id,
        Name = id,
        Version = "1.0.0",
        ApiVersion = PluginApi.Version,
        Factory = factory,
    };

    [TestMethod]
    public void Builtin_appearance_page_uses_radio_modes_and_color_swatches()
    {
        var descriptor = SettingsSchema.Describe(typeof(AppearanceSettings), id: SettingsKeys.Host("appearance"));

        Assert.AreEqual("Appearance", descriptor.Title);
        var fields = descriptor.Groups.SelectMany(group => group.Fields).ToArray();
        Assert.AreEqual(2, fields.Length);
        Assert.AreEqual(SettingControl.RadioButtons, fields[0].Control);
        CollectionAssert.AreEqual(new[] { "Follow system", "Light", "Dark" }, fields[0].Options.Select(o => o.Label).ToArray());
        Assert.AreEqual(SettingControl.ColorSwatches, fields[1].Control);
        Assert.AreEqual(9, fields[1].Options.Count);
        Assert.IsTrue(fields[1].Options.All(option =>
            !string.IsNullOrWhiteSpace(option.SwatchLightHex) &&
            !string.IsNullOrWhiteSpace(option.SwatchDarkHex)));
    }

    [TestMethod]
    public void Builtin_view_page_exposes_display_option_toggles()
    {
        var descriptor = SettingsSchema.Describe(typeof(ViewSettings), id: SettingsKeys.Host("view"));
        Assert.AreEqual("View", descriptor.Title);
        Assert.AreEqual("General", descriptor.Category);
        Assert.AreEqual(1, descriptor.Order);

        var fields = descriptor.Groups.SelectMany(group => group.Fields).ToArray();
        Assert.AreEqual(3, fields.Length);
        CollectionAssert.AreEqual(
            new[]
            {
                nameof(ViewSettings.SmoothInterpolation),
                nameof(ViewSettings.MappingCurveEnabled),
                nameof(ViewSettings.PhysicalScaleEnabled),
            },
            fields.Select(field => field.PropertyName).ToArray());
        Assert.IsTrue(fields.All(field => field.Kind == SettingFieldKind.Boolean));
        Assert.IsTrue(fields.All(field => field.Control == SettingControl.Toggle));
        var defaults = new ViewSettings();
        Assert.IsTrue(defaults.SmoothInterpolation);
        Assert.IsTrue(defaults.MappingCurveEnabled);
        Assert.IsTrue(defaults.PhysicalScaleEnabled);

        using var temp = new TempDirectory();
        var log = new TestPluginLog();
        using (var settings = new SettingsService(temp.SettingsPath, TimeSpan.Zero, log.Warn))
        using (var section = settings.GetSection<ViewSettings>(SettingsKeys.Host("view")))
        {
            Assert.IsTrue(section.Value.SmoothInterpolation);
            section.SetValue(nameof(ViewSettings.SmoothInterpolation), false);
            section.SetValue(nameof(ViewSettings.MappingCurveEnabled), false);
            section.SetValue(nameof(ViewSettings.PhysicalScaleEnabled), false);
            settings.Flush();
        }

        var document = JsonNode.Parse(File.ReadAllText(temp.SettingsPath))!;
        var saved = (JsonObject)document["sections"]!["app.view"]!;
        Assert.IsFalse((bool)saved["smoothInterpolation"]!);
        Assert.IsFalse((bool)saved["mappingCurveEnabled"]!);
        Assert.IsFalse((bool)saved["physicalScaleEnabled"]!);
    }

    [TestMethod]
    public void View_settings_binder_syncs_slice_state_both_ways_and_persists()
    {
        using var temp = new TempDirectory();
        var log = new TestPluginLog();
        var volume = new VolumeService();
        using var state = new Layeron.App.ViewModels.SliceViewerState(volume);

        using (var settings = new SettingsService(temp.SettingsPath, TimeSpan.Zero, log.Warn))
        using (var section = settings.GetSection<ViewSettings>(SettingsKeys.Host("view")))
        using (var binder = new ViewSettingsBinder(section, state))
        {
            Assert.IsTrue(state.CurveMode);
            Assert.IsTrue(state.PhysicalMode);

            section.Update(value =>
            {
                value.MappingCurveEnabled = false;
                value.PhysicalScaleEnabled = false;
            });
            Assert.IsFalse(state.CurveMode);
            Assert.IsFalse(state.PhysicalMode);

            state.SetCurveMode(true);
            state.SetPhysicalMode(true);
            Assert.IsTrue(section.Value.MappingCurveEnabled);
            Assert.IsTrue(section.Value.PhysicalScaleEnabled);
            state.SetCurveMode(false);
            state.SetPhysicalMode(false);
            settings.Flush();
        }

        var document = JsonNode.Parse(File.ReadAllText(temp.SettingsPath))!;
        var saved = (JsonObject)document["sections"]!["app.view"]!;
        Assert.IsFalse((bool)saved["mappingCurveEnabled"]!);
        Assert.IsFalse((bool)saved["physicalScaleEnabled"]!);

        // A fresh state/section restores the persisted toggles on startup.
        using (var settings = new SettingsService(temp.SettingsPath, TimeSpan.Zero, log.Warn))
        using (var section = settings.GetSection<ViewSettings>(SettingsKeys.Host("view")))
        using (var restoredState = new Layeron.App.ViewModels.SliceViewerState(volume))
        using (var restoredBinder = new ViewSettingsBinder(section, restoredState))
        {
            Assert.IsFalse(restoredState.CurveMode);
            Assert.IsFalse(restoredState.PhysicalMode);
        }
    }

    [TestMethod]
    public void Workspace_settings_persist_dock_and_toolbar_layout_strings()
    {
        using var temp = new TempDirectory();
        var log = new TestPluginLog();
        const string dock = "{\"layout\":{}}";
        var toolbar = ToolBarLayoutCodec.Serialize(
        [
            ["settings", "primary"],
            ["workspace"],
        ]);

        using (var settings = new SettingsService(temp.SettingsPath, TimeSpan.Zero, log.Warn))
        using (var section = settings.GetSection<WorkspaceSettings>(SettingsKeys.Host("workspace")))
        {
            section.Update(value =>
            {
                value.DockLayout = dock;
                value.ToolBarLayout = toolbar;
            });
            settings.Flush();
        }

        var document = JsonNode.Parse(File.ReadAllText(temp.SettingsPath))!;
        var saved = (JsonObject)document["sections"]!["app.workspace"]!;
        Assert.AreEqual(dock, (string?)saved["dockLayout"]);
        Assert.AreEqual(toolbar, (string?)saved["toolBarLayout"]);

        using (var settings = new SettingsService(temp.SettingsPath, TimeSpan.Zero, log.Warn))
        using (var section = settings.GetSection<WorkspaceSettings>(SettingsKeys.Host("workspace")))
        {
            Assert.AreEqual(dock, section.Value.DockLayout);
            Assert.AreEqual(toolbar, section.Value.ToolBarLayout);
        }
    }

    [TestMethod]
    public void Toolbar_layout_codec_normalizes_saved_bands_and_appends_new_groups()
    {
        IReadOnlyList<IReadOnlyList<string>> defaults =
        [
            ["primary", "workspace", "settings"],
        ];

        var saved = ToolBarLayoutCodec.Parse("[[\"settings\",\"unknown\"],[\"settings\",\"primary\"]]");
        Assert.IsNotNull(saved);
        var normalized = ToolBarLayoutCodec.Normalize(saved, defaults);
        CollectionAssert.AreEqual(new[] { "settings" }, normalized[0].ToArray());
        CollectionAssert.AreEqual(new[] { "primary", "workspace" }, normalized[1].ToArray());

        Assert.IsNull(ToolBarLayoutCodec.Parse("not json"));
        var fallback = ToolBarLayoutCodec.Normalize(ToolBarLayoutCodec.Parse(null), defaults);
        CollectionAssert.AreEqual(new[] { "primary", "workspace", "settings" }, fallback[0].ToArray());

        var emptySaved = ToolBarLayoutCodec.Normalize([], defaults);
        CollectionAssert.AreEqual(new[] { "primary", "workspace", "settings" }, emptySaved[0].ToArray());

        var serialized = ToolBarLayoutCodec.Serialize(normalized);
        var roundTrip = ToolBarLayoutCodec.Parse(serialized);
        Assert.IsNotNull(roundTrip);
        Assert.AreEqual("settings", roundTrip[0][0]);
        Assert.AreEqual("workspace", roundTrip[1][1]);
    }

    [TestMethod]
    public void Catalog_tracks_generated_and_custom_pages_through_plugin_reload_and_unload()
    {
        using var temp = new TempDirectory();
        var log = new TestPluginLog();
        using var settings = new SettingsService(temp.SettingsPath, TimeSpan.Zero, log.Warn);
        using var manager = new PluginManager(log);
        manager.DefineRootContract<ISettingsService>(settings, "Settings");
        manager.Points.DefinePoint<SettingsPageContribution>(
            displayName: "Settings pages",
            cardinality: ExtensionPointCardinality.Many);

        using var catalog = new SettingsPageCatalog(manager, log);
        var changed = 0;
        catalog.PagesChanged += () => changed++;
        catalog.AddBuiltin(new SettingsPageContribution
        {
            Id = SettingsKeys.Host("builtin"),
            Title = "内置",
            Category = "常规",
            Order = 0,
            ContentFactory = () => new TextBlock { Text = "builtin" },
        });

        manager.Add(Descriptor("test.plugin", context => new SettingsTestPlugin(context)));

        var loaded = manager.LoadAll();
        Assert.IsTrue(loaded.Success, string.Join("; ", loaded.Failed.Select(f => f.Reason)));
        Assert.IsTrue(manager.IsLoaded("test.plugin"));
        Assert.IsTrue(changed >= 2);

        var pages = catalog.GetPages();
        CollectionAssert.AreEqual(
            new[] { "app.builtin", "plugin.test.plugin.options", "plugin.test.plugin.custom" },
            pages.Select(page => page.Id).ToArray());

        var generated = catalog.Find("plugin.test.plugin.options");
        Assert.IsNotNull(generated);
        Assert.IsNotNull(generated.Generated);
        Assert.IsNotNull(generated.Generated.Section);
        Assert.AreEqual("生成页", generated.Title);
        Assert.IsNull(generated.ContentFactory);

        var custom = catalog.Find("plugin.test.plugin.custom");
        Assert.IsNotNull(custom);
        Assert.IsNotNull(custom.ContentFactory);
        Assert.AreEqual("自定义页", custom.Title);

        using (var section = settings.GetSection<TestPluginSettings>("plugin.test.plugin.options"))
        {
            Assert.AreEqual(2, section.Value.Count);
            section.SetValue("Count", 5);
            section.SetValue("Mode", AppTestMode.Manual);
            settings.Flush();
        }

        var document = JsonNode.Parse(File.ReadAllText(temp.SettingsPath))!;
        var saved = (JsonObject)document["sections"]!["plugin.test.plugin.options"]!;
        Assert.AreEqual(5, (int)saved["count"]!);
        Assert.AreEqual("Manual", (string?)saved["mode"]);
        Assert.IsFalse(saved.ContainsKey("enabled"));

        Assert.IsTrue(manager.Reload("test.plugin"));
        Assert.IsTrue(manager.IsLoaded("test.plugin"));
        Assert.AreEqual(3, catalog.GetPages().Count);
        Assert.IsNotNull(catalog.Find("plugin.test.plugin.options"));
        Assert.IsNotNull(catalog.Find("plugin.test.plugin.custom"));
        using (var reloaded = settings.GetSection<TestPluginSettings>("plugin.test.plugin.options"))
        {
            Assert.AreEqual(5, reloaded.Value.Count);
            Assert.AreEqual(AppTestMode.Manual, reloaded.Value.Mode);
        }

        Assert.IsTrue(manager.Unload("test.plugin"));
        Assert.IsFalse(manager.IsLoaded("test.plugin"));
        Assert.AreEqual(1, catalog.GetPages().Count);
        Assert.IsNull(catalog.Find("plugin.test.plugin.options"));
        Assert.IsNull(catalog.Find("plugin.test.plugin.custom"));
        Assert.AreEqual(1, catalog.GetPages()[0].Id == "app.builtin" ? 1 : 0);

        // JSON survives unload so the next activation restores the values.
        using (var next = settings.GetSection<TestPluginSettings>("plugin.test.plugin.options"))
        {
            Assert.AreEqual(5, next.Value.Count);
            Assert.AreEqual(AppTestMode.Manual, next.Value.Mode);
        }
    }

    [TestMethod]
    public void Invalid_page_definitions_fail_activation_without_leaking_pages()
    {
        using var temp = new TempDirectory();
        var log = new TestPluginLog();
        using var settings = new SettingsService(temp.SettingsPath, TimeSpan.Zero, log.Warn);
        using var manager = new PluginManager(log);
        manager.DefineRootContract<ISettingsService>(settings, "Settings");
        manager.Points.DefinePoint<SettingsPageContribution>(
            displayName: "Settings pages",
            cardinality: ExtensionPointCardinality.Many);
        using var catalog = new SettingsPageCatalog(manager, log);

        manager.Add(Descriptor("bad.settings", context => new BadSettingsPlugin(context)));
        manager.Add(Descriptor("duplicate.settings", context => new DuplicateSettingsPlugin(context)));
        var report = manager.LoadAll();

        Assert.IsFalse(report.Success);
        Assert.IsTrue(report.Failed.Any(failure => failure.PluginId == "bad.settings"));
        Assert.IsTrue(report.Failed.Any(failure => failure.PluginId == "duplicate.settings"));
        Assert.IsFalse(manager.IsLoaded("bad.settings"));
        Assert.IsFalse(manager.IsLoaded("duplicate.settings"));
        Assert.AreEqual(0, catalog.GetPages().Count);

        var point = manager.Points.GetPoint<SettingsPageContribution>();
        Assert.IsNotNull(point);
        Assert.AreEqual(0, point.Count);
    }

    [TestMethod]
    public void Content_host_invokes_factories_lazily_and_disposes_on_removal_or_close()
    {
        var log = new TestPluginLog();
        using var host = new SettingsPageContentHost(log);
        var callsA = 0;
        var callsB = 0;
        var contentA = new List<DisposableContent>();
        var contentB = new List<DisposableContent>();

        var pageA = new SettingsPageContribution
        {
            Id = "plugin.demo.a",
            Title = "A",
            ContentFactory = () =>
            {
                callsA++;
                var content = new DisposableContent();
                contentA.Add(content);
                return content;
            },
        };
        var pageB = new SettingsPageContribution
        {
            Id = "plugin.demo.b",
            Title = "B",
            ContentFactory = () =>
            {
                callsB++;
                var content = new DisposableContent();
                contentB.Add(content);
                return content;
            },
        };

        Assert.AreEqual(0, callsA);
        Assert.AreEqual(0, callsB);

        Assert.IsTrue(host.Show(pageA));
        Assert.AreEqual(1, callsA);
        Assert.AreEqual(0, callsB);
        Assert.AreSame(contentA[0], host.CurrentContent);
        Assert.AreEqual("plugin.demo.a", host.CurrentPageId);

        Assert.IsFalse(host.Show(pageA));
        Assert.AreEqual(1, callsA);

        Assert.IsTrue(host.Show(pageB));
        Assert.AreEqual(1, callsB);
        Assert.AreSame(contentB[0], host.CurrentContent);
        Assert.AreEqual(0, contentA[0].DisposeCalls);
        Assert.AreEqual(0, contentB[0].DisposeCalls);

        // Switching back reuses the cached control instead of calling the factory again.
        Assert.IsTrue(host.Show(pageA));
        Assert.AreEqual(1, callsA);
        Assert.AreSame(contentA[0], host.CurrentContent);
        Assert.AreEqual(0, contentB[0].DisposeCalls);

        // Removing a hidden page disposes its cached control immediately.
        host.RemovePagesNotIn(new HashSet<string>(StringComparer.Ordinal) { pageA.Id });
        Assert.AreEqual(1, contentB[0].DisposeCalls);
        Assert.AreEqual(0, contentA[0].DisposeCalls);
        Assert.AreEqual("plugin.demo.a", host.CurrentPageId);

        // Removing the visible page detaches then disposes it; a later show creates a fresh control.
        Assert.IsTrue(host.Remove(pageA.Id));
        Assert.AreEqual(1, contentA[0].DisposeCalls);
        Assert.IsNull(host.CurrentPageId);
        Assert.IsNull(host.CurrentContent);
        Assert.IsFalse(host.Remove(pageA.Id));

        Assert.IsTrue(host.Show(pageA));
        Assert.AreEqual(2, callsA);
        Assert.AreSame(contentA[1], host.CurrentContent);

        host.Dispose();
        host.Dispose();
        Assert.AreEqual(1, contentA[0].DisposeCalls);
        Assert.AreEqual(1, contentA[1].DisposeCalls);
        Assert.AreEqual(1, contentB[0].DisposeCalls);
        Assert.IsNull(host.CurrentContent);
        Assert.IsEmpty(log.Errors);
    }

    [TestMethod]
    public void Content_host_handles_null_throwing_factories_and_throwing_disposal()
    {
        var log = new TestPluginLog();
        var host = new SettingsPageContentHost(log);

        var nullPage = new SettingsPageContribution
        {
            Id = "plugin.demo.null",
            Title = "Null",
            ContentFactory = () => null!,
        };
        var throwPage = new SettingsPageContribution
        {
            Id = "plugin.demo.throw",
            Title = "Throw",
            ContentFactory = () => throw new InvalidOperationException("factory boom"),
        };
        var disposePage = new SettingsPageContribution
        {
            Id = "plugin.demo.dispose",
            Title = "Dispose",
            ContentFactory = () => new ThrowingDisposeContent(),
        };

        Assert.IsTrue(host.Show(nullPage));
        Assert.IsNotNull(host.CurrentContent);
        Assert.IsTrue(host.Show(throwPage));
        Assert.IsNotNull(host.CurrentContent);
        Assert.IsTrue(host.Show(disposePage));
        Assert.IsNotNull(host.CurrentContent);
        Assert.IsTrue(log.Errors.Any(error => error.Contains("factory boom", StringComparison.Ordinal)));

        host.Dispose();
        Assert.IsTrue(log.Errors.Any(error => error.Contains("dispose boom", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void Generated_view_subscribes_lazily_and_releases_section_on_dispose()
    {
        var section = new FakeSection();
        var descriptor = SettingsSchema.Describe(typeof(TestPluginSettings), id: "plugin.test.options");
        var warnings = new List<string>();
        var view = new GeneratedSettingsPageView(new GeneratedSettingsPage(section, descriptor), warnings.Add);

        Assert.IsNotNull(view.Root);
        Assert.AreEqual(1, section.Subscribers);

        view.Dispose();
        view.Dispose();
        Assert.AreEqual(0, section.Subscribers);
        Assert.IsEmpty(warnings);
    }
}
