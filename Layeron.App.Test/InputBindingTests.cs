using System.Text.Json.Nodes;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Layeron.App.Input;
using Layeron.Contracts;
using Layeron.Contracts.UI;
using Layeron.Core;
using Layeron.Localization;
using Layeron.Plugin;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Layeron.App.Test;

internal sealed class InputBindingsTestPlugin(IPluginContext context) : IPlugin
{
    public static IInputBindingsService? SeenService;
    public static int Executions;

    public void Activate()
    {
        SeenService = context.Registry.Require<IInputBindingsService>();
        context.AddCommand(new CommandContribution
        {
            Id = "hello",
            Title = "插件命令",
            Description = "插件命令说明",
            Category = "插件",
            DefaultKeys = ["Primary+Alt+H"],
            Execute = () => Executions++,
        });
        context.AddInteractionAction(new InteractionBindingContribution
        {
            Id = "turn",
            Title = "插件转向",
            Description = "插件交互说明",
            Context = "viewer",
            DefaultGestures = ["Alt+Wheel"],
        });
    }
}

internal sealed class BadInputPlugin(IPluginContext context) : IPlugin
{
    public void Activate()
    {
        context.AddCommand(new CommandContribution
        {
            Id = "bad",
            Title = "坏命令",
            DefaultKeys = ["Ctrl+C"],
            Execute = () => { },
        });
    }
}

internal sealed class DuplicateInputPlugin(IPluginContext context) : IPlugin
{
    public void Activate()
    {
        var command = new CommandContribution
        {
            Id = "same",
            Title = "一",
            Execute = () => { },
        };
        context.AddCommand(command);
        context.AddCommand(command with { Title = "二" });
    }
}

[TestClass]
public sealed class InputBindingTests
{
    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Root = Path.Combine(Path.GetTempPath(), "LayeronInputTests", Guid.NewGuid().ToString("N"));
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

    private sealed class Environment : IDisposable
    {
        public Environment(string settingsPath)
        {
            Log = new TestPluginLog();
            Settings = new SettingsService(settingsPath, TimeSpan.Zero, Log.Warn);
            Plugins = new PluginManager(Log);
            Plugins.Points.DefinePoint<CommandContribution>(
                displayName: "Commands",
                cardinality: ExtensionPointCardinality.Many);
            Plugins.Points.DefinePoint<InteractionBindingContribution>(
                displayName: "Interactions",
                cardinality: ExtensionPointCardinality.Many);
            Bindings = new InputBindingService(Settings, Plugins, Log);
            Plugins.DefineRootContract<IInputBindingsService>(Bindings, displayName: "Input");
        }

        public TestPluginLog Log { get; }

        public SettingsService Settings { get; }

        public PluginManager Plugins { get; }

        public InputBindingService Bindings { get; }

        public void Dispose()
        {
            Bindings.Dispose();
            Plugins.Dispose();
            Settings.Dispose();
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

    private static HostCommandDefinition Command(
        string id,
        string title = "命令",
        string category = "测试",
        int order = 100,
        IReadOnlyList<string>? defaults = null,
        Action? execute = null) =>
        new(
            "layeron.test." + id,
            title,
            category,
            order,
            execute ?? (() => { }),
            defaults);

    [TestMethod]
    public void Interaction_gesture_parses_formats_and_matches_key_conditions()
    {
        Assert.IsTrue(InteractionGesture.TryParse("Shift+Wheel", out var zoom));
        Assert.AreEqual(InteractionTrigger.Wheel, zoom.Trigger);
        Assert.AreEqual(ModifierKeys.Shift, zoom.Modifiers);
        Assert.AreEqual("Shift+Wheel", zoom.ToString());
        Assert.AreEqual("Shift + Wheel", zoom.ToDisplayString());
        Assert.AreEqual(1, zoom.Specificity);

        Assert.IsTrue(InteractionGesture.TryParse("Space+LeftButton", out var spacePan));
        Assert.AreEqual(Key.Space, spacePan.HoldKey);
        Assert.AreEqual(InteractionTrigger.LeftButton, spacePan.Trigger);
        Assert.AreEqual("Space+LeftButton", spacePan.ToString());
        Assert.AreEqual("Space + Left Button", spacePan.ToDisplayString());
        Assert.AreEqual(1, spacePan.Specificity);

        Assert.IsTrue(InteractionGesture.TryParse("Primary+LeftButton", out var paint));
        Assert.AreEqual(ModifierKeys.Control, paint.ResolvedModifiers);
        Assert.AreEqual("Ctrl + Left Button", paint.ToDisplayString());
        Assert.IsTrue(paint.KeyConditionMatches(ModifierKeys.Control, []));
        Assert.IsTrue(paint.KeyConditionMatches(ModifierKeys.Control | ModifierKeys.Shift, []));
        Assert.IsFalse(paint.KeyConditionMatches(ModifierKeys.None, []));
        Assert.IsFalse(paint.KeyConditionMatches(ModifierKeys.Alt, []));

        Assert.IsTrue(InteractionGesture.TryParse("Primary", out var hold));
        Assert.AreEqual(InteractionTrigger.Hold, hold.Trigger);
        Assert.AreEqual("Primary", hold.ToString());
        Assert.AreEqual("Hold Ctrl", hold.ToDisplayString());
        Assert.IsFalse(hold.HasPointerTrigger);
        Assert.IsTrue(hold.KeyConditionMatches(ModifierKeys.Control, []));

        // A bare key is a discrete key press (PageUp / PageDown / Space); holding a key alone is explicit.
        Assert.IsTrue(InteractionGesture.TryParse("Space", out var pressSpace));
        Assert.AreEqual(Key.Space, pressSpace.HoldKey);
        Assert.AreEqual(InteractionTrigger.KeyPress, pressSpace.Trigger);
        Assert.AreEqual("Space", pressSpace.ToString());
        Assert.IsTrue(pressSpace.IsKeyboardTrigger);
        Assert.IsFalse(pressSpace.HasPointerTrigger);
        Assert.IsTrue(pressSpace.KeyPressMatches(Key.Space, ModifierKeys.None));
        Assert.IsFalse(pressSpace.KeyPressMatches(Key.Space, ModifierKeys.Control));
        Assert.IsFalse(pressSpace.KeyPressMatches(Key.Tab, ModifierKeys.None));

        Assert.IsTrue(InteractionGesture.TryParse("Space+Hold", out var holdSpace));
        Assert.AreEqual(Key.Space, holdSpace.HoldKey);
        Assert.AreEqual(InteractionTrigger.Hold, holdSpace.Trigger);
        Assert.AreEqual("Space+Hold", holdSpace.ToString());
        Assert.AreEqual("Hold Space", holdSpace.ToDisplayString());
        Assert.IsTrue(holdSpace.KeyConditionMatches(ModifierKeys.None, [Key.Space]));
        Assert.IsFalse(holdSpace.KeyConditionMatches(ModifierKeys.None, [Key.Tab]));

        Assert.IsTrue(InteractionGesture.TryParse("PageDown", out var pageDown));
        Assert.AreEqual(InteractionTrigger.KeyPress, pageDown.Trigger);
        Assert.AreEqual(Key.PageDown, pageDown.HoldKey);
        Assert.AreEqual("PageDown", pageDown.ToString());
        Assert.AreEqual("PgDn", pageDown.ToDisplayString());
        Assert.IsTrue(InteractionGesture.TryParse("Ctrl+PageUp", out var ctrlPageUp));
        Assert.AreEqual("Ctrl+PageUp", ctrlPageUp.ToString());
        Assert.AreEqual("Ctrl + PgUp", ctrlPageUp.ToDisplayString());
        Assert.IsTrue(ctrlPageUp.KeyPressMatches(Key.PageUp, ModifierKeys.Control));
        Assert.IsFalse(ctrlPageUp.KeyPressMatches(Key.PageUp, ModifierKeys.None));

        Assert.IsTrue(InteractionGesture.TryParse("LeftButton", out var pan));
        Assert.AreEqual(InteractionTrigger.LeftButton, pan.Trigger);
        Assert.IsTrue(pan.HasPointerTrigger);
        Assert.IsTrue(pan.KeyConditionMatches(ModifierKeys.Control, []));

        Assert.IsFalse(InteractionGesture.TryParse("", out _));
        Assert.IsFalse(InteractionGesture.TryParse("Hold", out _));
        Assert.IsFalse(InteractionGesture.TryParse("Press", out _));
        Assert.IsFalse(InteractionGesture.TryParse("Primary+Wheel+LeftButton", out _));
        Assert.IsFalse(InteractionGesture.TryParse("Primary+NotAKey+Wheel", out _));
    }

    private sealed class TestLocalizationSource(LocalizationCatalog catalog) : ILocalizationSource
    {
        public string Name => "test";

        public IReadOnlyList<LocalizationCatalog> Load() => [catalog];
    }

    [TestMethod]
    public void Interaction_gesture_display_uses_the_active_language_catalog()
    {
        var options = new LocalizationOptions();
        options.Sources.Add(new TestLocalizationSource(new LocalizationCatalog(
            "zh-CN",
            "简体中文",
            new Dictionary<string, string>
            {
                ["gesture.holdPrefix"] = "按住 {0}",
                ["gesture.trigger.wheel"] = "滚轮",
                ["gesture.trigger.leftButton"] = "左键",
                ["gesture.trigger.rightButton"] = "右键",
                ["gesture.trigger.middleButton"] = "中键",
                ["gesture.trigger.hold"] = "按住",
                ["gesture.key.space"] = "空格",
                ["gesture.key.none"] = "无",
                ["gesture.unbound"] = "未绑定",
            })));
        var localization = new LocalizationService(options);
        Assert.IsTrue(localization.SetLanguage("zh-CN"));

        Assert.IsTrue(InteractionGesture.TryParse("Shift+Wheel", out var zoom));
        Assert.AreEqual("Shift + 滚轮", zoom.ToDisplayString(localization));
        Assert.IsTrue(InteractionGesture.TryParse("Primary+LeftButton", out var paint));
        Assert.AreEqual("Ctrl + 左键", paint.ToDisplayString(localization));
        Assert.IsTrue(InteractionGesture.TryParse("Space+Hold", out var holdSpace));
        Assert.AreEqual("按住 空格", holdSpace.ToDisplayString(localization));
        Assert.AreEqual("无", InteractionGesture.FormatKeyName(Key.None, localization));
    }

    [TestMethod]
    public void Command_shortcuts_validate_conflicts_and_sync_to_the_window()
    {
        using var temp = new TempDirectory();
        using var env = new Environment(temp.SettingsPath);
        var executed = 0;

        var open = env.Bindings.RegisterHostCommand(Command("open", "打开", order: 10, defaults: ["Primary+O"], execute: () => executed++));
        var reset = env.Bindings.RegisterHostCommand(Command("reset", "重置", order: 20, defaults: ["Primary+0"]));

        using var window = new Window();
        env.Bindings.AttachWindow(window);

        var states = env.Bindings.GetCommandBindings();
        Assert.AreEqual(2, states.Count);
        Assert.IsFalse(states[0].AllowSpaceKey);
        Assert.AreEqual("Ctrl+O", env.Bindings.GetCommandShortcutText("layeron.test.open"));
        CollectionAssert.AreEqual(new[] { "Primary+O" }, states[0].EffectiveKeys.ToArray());
        Assert.IsTrue(window.InputMap.TryGetPrimaryGesture(open, out var openGesture));
        Assert.AreEqual(Key.O, openGesture.Key);
        Assert.IsTrue(window.InputMap.TryGetPrimaryGesture(reset, out _));

        Assert.IsTrue(window.CommandRouter.ExecuteAsync(open).AsTask().GetAwaiter().GetResult());
        Assert.AreEqual(1, executed);

        // Validation: bare typing keys and standard edit shortcuts are rejected; function keys work.
        Assert.IsTrue(InputBindingService.TryValidateCommandShortcut("Primary+Shift+O", out var portable, out _));
        Assert.AreEqual("Primary+Shift+O", portable);
        Assert.AreEqual("Ctrl+Shift+O", InputBindingService.FormatCommandShortcut(portable));
        Assert.IsTrue(InputBindingService.TryValidateCommandShortcut("F5", out _, out _));
        Assert.IsFalse(InputBindingService.TryValidateCommandShortcut("A", out _, out var bareError));
        Assert.IsTrue(bareError.Contains("F1", StringComparison.Ordinal));
        Assert.IsFalse(InputBindingService.TryValidateCommandShortcut("Ctrl+C", out _, out _));
        Assert.IsFalse(InputBindingService.TryValidateCommandShortcut("Ctrl+Shift+Z", out _, out _));
        Assert.IsFalse(InputBindingService.TryValidateCommandShortcut("Primary+Nope", out _, out _));
        Assert.IsFalse(InputBindingService.TryValidateCommandShortcut("Space", out _, out _));
        Assert.IsTrue(InputBindingService.TryValidateCommandShortcut("Space", out var spaceKey, out _, allowSpaceKey: true));
        Assert.AreEqual("Space", spaceKey);
        Assert.AreEqual("Space", InputBindingService.FormatCommandShortcut(spaceKey));

        env.Bindings.SetCommandBinding("layeron.test.open", ["Ctrl+Shift+O"]);
        Assert.AreEqual("Ctrl+Shift+O", env.Bindings.GetCommandShortcutText("layeron.test.open"));
        Assert.IsTrue(window.InputMap.TryGetPrimaryGesture(open, out openGesture));
        Assert.AreEqual(Key.O, openGesture.Key);
        Assert.AreEqual(ModifierKeys.Control | ModifierKeys.Shift, openGesture.Modifiers);

        // Clearing creates an explicit disabled override and removes the input-map mapping.
        env.Bindings.SetCommandBinding("layeron.test.open", []);
        var disabled = env.Bindings.GetCommandBindings().Single(command => command.Id == "layeron.test.open");
        Assert.IsTrue(disabled.IsOverridden);
        Assert.IsTrue(disabled.IsDisabled);
        Assert.AreEqual(0, disabled.EffectiveKeys.Count);
        Assert.IsNull(env.Bindings.GetCommandShortcutText("layeron.test.open"));
        Assert.IsFalse(window.InputMap.TryGetPrimaryGesture(open, out _));

        // Disabling a shortcut only removes the keyboard mapping; menus/toolbars can still execute the command.
        Assert.IsTrue(window.CommandRouter.ExecuteAsync(open).AsTask().GetAwaiter().GetResult());
        Assert.AreEqual(2, executed);

        Assert.IsTrue(env.Bindings.ResetCommandBinding("layeron.test.open"));
        Assert.IsFalse(env.Bindings.ResetCommandBinding("layeron.test.open"));
        Assert.AreEqual("Ctrl+O", env.Bindings.GetCommandShortcutText("layeron.test.open"));
        Assert.IsTrue(window.InputMap.TryGetPrimaryGesture(open, out _));
    }

    [TestMethod]
    public void Space_shortcut_is_opt_in_and_works_as_a_default_command_binding()
    {
        using var temp = new TempDirectory();
        using var env = new Environment(temp.SettingsPath);

        Assert.ThrowsExactly<InvalidOperationException>(() =>
            env.Bindings.RegisterHostCommand(Command("watch", defaults: ["Space"])));
        Assert.AreEqual(0, env.Bindings.GetCommandBindings().Count);

        var fullscreen = env.Bindings.RegisterHostCommand(new HostCommandDefinition(
            "layeron.test.fullscreen",
            "全屏文档窗口",
            "视图",
            140,
            () => { },
            DefaultKeys: ["Space"],
            AllowSpaceKey: true));

        var info = env.Bindings.GetCommandBindings().Single();
        Assert.IsTrue(info.AllowSpaceKey);
        Assert.AreEqual("Space", info.EffectiveKeys.Single());
        Assert.AreEqual("Space", env.Bindings.GetCommandShortcutText("layeron.test.fullscreen"));

        using var window = new Window();
        env.Bindings.AttachWindow(window);
        Assert.IsTrue(window.InputMap.TryGetPrimaryGesture(fullscreen, out var gesture));
        Assert.AreEqual(Key.Space, gesture.Key);
        Assert.AreEqual(ModifierKeys.None, gesture.Modifiers);

        env.Bindings.SetCommandBinding("layeron.test.fullscreen", ["Space"]);
        Assert.AreEqual("Space", env.Bindings.GetCommandShortcutText("layeron.test.fullscreen"));
        Assert.ThrowsExactly<ArgumentException>(() =>
            env.Bindings.SetCommandBinding("layeron.test.fullscreen", ["A"]));
        Assert.ThrowsExactly<ArgumentException>(() =>
            env.Bindings.SetCommandBinding("layeron.test.fullscreen", ["Shift+Space"]));

        env.Bindings.ResetCommandBinding("layeron.test.fullscreen");
        Assert.AreEqual("Space", env.Bindings.GetCommandShortcutText("layeron.test.fullscreen"));
    }

    [TestMethod]
    public void Command_conflicts_use_override_host_plugin_then_registration_priority()
    {
        using var temp = new TempDirectory();
        using var env = new Environment(temp.SettingsPath);

        env.Bindings.RegisterHostCommand(Command("alpha", "甲", defaults: ["Primary+K"], execute: () => { }));
        env.Bindings.RegisterHostCommand(Command("beta", "乙", defaults: ["Primary+K"], execute: () => { }));
        env.Bindings.RegisterHostCommand(Command("delta", "丁", defaults: ["Primary+L"], execute: () => { }));
        env.Bindings.RegisterHostCommand(Command("gamma", "丙", defaults: ["Primary+L, Primary+M"], execute: () => { }));

        var states = env.Bindings.GetCommandBindings().ToDictionary(state => state.Id, StringComparer.Ordinal);
        var alpha = states["layeron.test.alpha"];
        var beta = states["layeron.test.beta"];
        Assert.AreEqual(1, alpha.EffectiveKeys.Count);
        Assert.AreEqual(0, beta.EffectiveKeys.Count, "the earlier default wins an exact default/default conflict");
        CollectionAssert.Contains(alpha.ConflictWith.ToArray(), "layeron.test.beta");
        CollectionAssert.Contains(beta.ConflictWith.ToArray(), "layeron.test.alpha");

        var gamma = states["layeron.test.gamma"];
        var delta = states["layeron.test.delta"];
        Assert.AreEqual(0, gamma.EffectiveKeys.Count, "a longer chord is unreachable while a shorter prefix is bound");
        Assert.AreEqual(1, delta.EffectiveKeys.Count);
        CollectionAssert.Contains(gamma.ConflictWith.ToArray(), "layeron.test.delta");

        // A user override outranks the other command's default binding.
        var conflicts = env.Bindings.CheckCommandConflicts("layeron.test.beta", ["Primary+K"]);
        CollectionAssert.Contains(conflicts.ToArray(), "layeron.test.alpha");
        env.Bindings.SetCommandBinding("layeron.test.beta", ["Primary+J"]);
        states = env.Bindings.GetCommandBindings().ToDictionary(state => state.Id, StringComparer.Ordinal);
        Assert.AreEqual(1, states["layeron.test.beta"].EffectiveKeys.Count);
        Assert.AreEqual(0, states["layeron.test.beta"].ConflictWith.Count);
        CollectionAssert.AreEqual(new[] { "Primary+J" }, states["layeron.test.beta"].EffectiveKeys.ToArray());

        // The override now shadows the host default of another command.
        env.Bindings.SetCommandBinding("layeron.test.beta", ["Primary+K"]);
        states = env.Bindings.GetCommandBindings().ToDictionary(state => state.Id, StringComparer.Ordinal);
        Assert.AreEqual(1, states["layeron.test.beta"].EffectiveKeys.Count);
        Assert.AreEqual(0, states["layeron.test.alpha"].EffectiveKeys.Count);
        Assert.IsTrue(states["layeron.test.alpha"].ConflictWith.Contains("layeron.test.beta"));

        // Disabling the override restores the defaults and their original winner.
        env.Bindings.ResetCommandBinding("layeron.test.beta");
        states = env.Bindings.GetCommandBindings().ToDictionary(state => state.Id, StringComparer.Ordinal);
        Assert.AreEqual(1, states["layeron.test.alpha"].EffectiveKeys.Count);
        Assert.AreEqual(0, states["layeron.test.beta"].EffectiveKeys.Count);
    }

    [TestMethod]
    public void Command_overrides_persist_only_overrides_and_preserve_unknown_ids()
    {
        using var temp = new TempDirectory();
        using (var env = new Environment(temp.SettingsPath))
        {
            env.Bindings.RegisterHostCommand(Command("open", defaults: ["Primary+O"]));
            env.Bindings.RegisterHostCommand(Command("reset", defaults: ["Primary+0"]));

            // Simulate a hand-edited/plugin override for an id that is not currently loaded.
            using (var section = env.Settings.GetSection<KeybindingSettings>(InputKeys.Section))
            {
                section.Update(settings => settings.Commands["policy.ghost.action"] = ["Ctrl+Alt+G"]);
            }

            env.Bindings.SetCommandBinding("layeron.test.open", ["Ctrl+Shift+O"]);
            env.Bindings.SetCommandBinding("layeron.test.reset", []);
            env.Settings.Flush();

            var document = JsonNode.Parse(File.ReadAllText(temp.SettingsPath))!;
            var overrides = (JsonObject)document["sections"]!["app.keybindings"]!["commands"]!;
            Assert.AreEqual("Ctrl+Shift+O", (string?)overrides["layeron.test.open"]![0]);
            Assert.AreEqual(0, ((JsonArray)overrides["layeron.test.reset"]!).Count);
            Assert.AreEqual("Ctrl+Alt+G", (string?)overrides["policy.ghost.action"]![0]);
            Assert.IsFalse(overrides.ContainsKey("layeron.test.unknown"));
            Assert.AreEqual(3, overrides.Count);
        }

        using (var env = new Environment(temp.SettingsPath))
        {
            env.Bindings.RegisterHostCommand(Command("open", defaults: ["Primary+O"]));
            env.Bindings.RegisterHostCommand(Command("reset", defaults: ["Primary+0"]));

            var states = env.Bindings.GetCommandBindings().ToDictionary(state => state.Id, StringComparer.Ordinal);
            Assert.AreEqual("Ctrl+Shift+O", states["layeron.test.open"].EffectiveKeys[0]);
            Assert.AreEqual("Ctrl+Shift+O", env.Bindings.GetCommandShortcutText("layeron.test.open"));
            Assert.IsTrue(states["layeron.test.reset"].IsDisabled);
            Assert.AreEqual(0, states["layeron.test.reset"].EffectiveKeys.Count);
            Assert.AreEqual(0, env.Bindings.CheckCommandConflicts("layeron.test.reset", []).Count);

            // Unknown ids stay in the document across rewrites of known entries.
            env.Bindings.SetCommandBinding("layeron.test.open", ["Ctrl+Alt+O"]);
            env.Settings.Flush();
            var document = JsonNode.Parse(File.ReadAllText(temp.SettingsPath))!;
            var overrides = (JsonObject)document["sections"]!["app.keybindings"]!["commands"]!;
            Assert.AreEqual("Ctrl+Alt+G", (string?)overrides["policy.ghost.action"]![0]);
        }
    }

    [TestMethod]
    public void Host_interactions_match_by_specificity_and_support_overrides()
    {
        using var temp = new TempDirectory();
        using var env = new Environment(temp.SettingsPath);
        SliceInput.RegisterHostInteractions(env.Bindings);

        var states = env.Bindings.GetInteractionBindings(SliceInput.Context)
            .ToDictionary(state => state.ActionId, StringComparer.Ordinal);
        Assert.AreEqual(6, states.Count);
        CollectionAssert.Contains(states[SliceInput.Pan].EffectiveGestures.ToArray(), "MiddleButton");
        Assert.IsFalse(states[SliceInput.Pan].EffectiveGestures.Contains("Space+LeftButton"));
        Assert.AreEqual("PageUp", states[SliceInput.PreviousSlice].EffectiveGestures.Single());
        Assert.AreEqual("PageDown", states[SliceInput.NextSlice].EffectiveGestures.Single());

        InteractionMatch Match(InteractionTrigger trigger, ModifierKeys modifiers, params Key[] held) =>
            env.Bindings.TryMatchInteraction(SliceInput.Context, trigger, modifiers, held, out var match)
                ? match
                : throw new AssertFailedException($"No interaction matched {trigger} with {modifiers}.");

        Assert.AreEqual(SliceInput.Step, Match(InteractionTrigger.Wheel, ModifierKeys.None).ActionId);
        Assert.AreEqual(SliceInput.Zoom, Match(InteractionTrigger.Wheel, ModifierKeys.Shift).ActionId);
        Assert.AreEqual(SliceInput.Pan, Match(InteractionTrigger.LeftButton, ModifierKeys.None).ActionId);
        Assert.AreEqual(SliceInput.Pan, Match(InteractionTrigger.LeftButton, ModifierKeys.Control).ActionId);
        Assert.AreEqual(SliceInput.Crosshair, Match(InteractionTrigger.RightButton, ModifierKeys.None).ActionId);
        Assert.AreEqual(SliceInput.Pan, Match(InteractionTrigger.MiddleButton, ModifierKeys.None).ActionId);
        Assert.AreEqual(SliceInput.Pan, Match(InteractionTrigger.MiddleButton, ModifierKeys.Control).ActionId);

        Assert.AreEqual(SliceInput.Pan, Match(InteractionTrigger.LeftButton, ModifierKeys.Control, Key.Space).ActionId);

        Assert.IsTrue(env.Bindings.TryMatchKeyPress(SliceInput.Context, Key.PageUp, ModifierKeys.None, out var keyMatch));
        Assert.AreEqual(SliceInput.PreviousSlice, keyMatch.ActionId);
        Assert.IsTrue(env.Bindings.TryMatchKeyPress(SliceInput.Context, Key.PageDown, ModifierKeys.None, out keyMatch));
        Assert.AreEqual(SliceInput.NextSlice, keyMatch.ActionId);
        Assert.IsFalse(env.Bindings.TryMatchKeyPress(SliceInput.Context, Key.PageDown, ModifierKeys.Control, out _));
        Assert.IsFalse(env.Bindings.IsHoldKeyUsed(SliceInput.Context, Key.Space));
        Assert.IsFalse(env.Bindings.IsHoldKeyUsed(SliceInput.Context, Key.PageDown));
        env.Bindings.RegisterHostInteraction(new HostInteractionDefinition(
            "layeron.test.hold",
            "按住空格",
            "测试",
            SliceInput.Context,
            200,
            ["Space+Hold"]));
        Assert.IsTrue(env.Bindings.IsHoldKeyUsed(SliceInput.Context, Key.Space));

        // Rebind slice stepping to Ctrl+PageUp/Ctrl+PageDown; plain PageDown no longer matches.
        env.Bindings.SetInteractionBinding(SliceInput.PreviousSlice, ["Ctrl+PageUp"]);
        env.Bindings.SetInteractionBinding(SliceInput.NextSlice, ["Ctrl+PageDown"]);
        Assert.IsFalse(env.Bindings.TryMatchKeyPress(SliceInput.Context, Key.PageUp, ModifierKeys.None, out _));
        Assert.IsTrue(env.Bindings.TryMatchKeyPress(SliceInput.Context, Key.PageUp, ModifierKeys.Control, out keyMatch));
        Assert.AreEqual(SliceInput.PreviousSlice, keyMatch.ActionId);
        Assert.IsTrue(env.Bindings.TryMatchKeyPress(SliceInput.Context, Key.PageDown, ModifierKeys.Control, out keyMatch));
        Assert.AreEqual(SliceInput.NextSlice, keyMatch.ActionId);
        env.Bindings.ResetInteractionBinding(SliceInput.PreviousSlice);
        env.Bindings.ResetInteractionBinding(SliceInput.NextSlice);

        // Rebind zoom to Ctrl+wheel: Ctrl+wheel zooms, Shift+wheel falls back to base wheel paging.
        Assert.IsTrue(InputBindingService.TryValidateInteractionGesture("Primary+Wheel", out var canonical, out _));
        Assert.AreEqual("Primary+Wheel", canonical);
        env.Bindings.SetInteractionBinding(SliceInput.Zoom, ["Primary+Wheel"]);
        Assert.AreEqual(SliceInput.Zoom, Match(InteractionTrigger.Wheel, ModifierKeys.Control).ActionId);
        Assert.AreEqual(SliceInput.Step, Match(InteractionTrigger.Wheel, ModifierKeys.Shift).ActionId);

        Assert.IsFalse(InputBindingService.TryValidateInteractionGesture("Hold", out _, out _));
        Assert.IsFalse(InputBindingService.TryValidateInteractionGesture("Primary+Wheel+LeftButton", out _, out _));
        Assert.IsTrue(InputBindingService.TryValidateInteractionGesture("Space+LeftButton", out var space, out _));
        Assert.AreEqual("Space+LeftButton", space);
        Assert.IsTrue(InputBindingService.TryValidateInteractionGesture("PageDown", out var pageDown, out _));
        Assert.AreEqual("PageDown", pageDown);
        Assert.IsTrue(InputBindingService.TryValidateInteractionGesture("Ctrl+PageUp", out var ctrlPageUp, out _));
        Assert.AreEqual("Ctrl+PageUp", ctrlPageUp);
    }

    [TestMethod]
    public void Interaction_exact_conflicts_shadow_lower_priority_and_specificity_is_not_a_conflict()
    {
        using var temp = new TempDirectory();
        using var env = new Environment(temp.SettingsPath);
        SliceInput.RegisterHostInteractions(env.Bindings);

        env.Bindings.RegisterHostInteraction(new HostInteractionDefinition(
            "layeron.test.pan",
            "测试平移",
            "测试",
            SliceInput.Context,
            100,
            ["LeftButton"]));

        var states = env.Bindings.GetInteractionBindings(SliceInput.Context)
            .ToDictionary(state => state.ActionId, StringComparer.Ordinal);
        Assert.AreEqual(2, states[SliceInput.Pan].EffectiveGestures.Count);
        Assert.AreEqual(0, states["layeron.test.pan"].EffectiveGestures.Count);
        Assert.IsTrue(states[SliceInput.Pan].ConflictWith.Contains("layeron.test.pan"));
        Assert.IsTrue(states["layeron.test.pan"].ConflictWith.Contains(SliceInput.Pan));

        var conflicts = env.Bindings.CheckInteractionConflicts("layeron.test.pan", ["LeftButton"]);
        CollectionAssert.Contains(conflicts.ToArray(), SliceInput.Pan);

        // A user override outranks the host default even when the gesture is identical.
        env.Bindings.SetInteractionBinding("layeron.test.pan", ["LeftButton"]);
        states = env.Bindings.GetInteractionBindings(SliceInput.Context)
            .ToDictionary(state => state.ActionId, StringComparer.Ordinal);
        Assert.AreEqual(1, states["layeron.test.pan"].EffectiveGestures.Count);
        Assert.AreEqual(1, states[SliceInput.Pan].EffectiveGestures.Count);

        // A different modifier set on the same trigger is not a conflict; both remain effective.
        env.Bindings.SetInteractionBinding("layeron.test.pan", ["Alt+LeftButton"]);
        states = env.Bindings.GetInteractionBindings(SliceInput.Context)
            .ToDictionary(state => state.ActionId, StringComparer.Ordinal);
        Assert.AreEqual(1, states["layeron.test.pan"].EffectiveGestures.Count);
        Assert.AreEqual(2, states[SliceInput.Pan].EffectiveGestures.Count);
        Assert.AreEqual(0, states["layeron.test.pan"].ConflictWith.Count);

        env.Bindings.ResetInteractionBinding("layeron.test.pan");
        states = env.Bindings.GetInteractionBindings(SliceInput.Context)
            .ToDictionary(state => state.ActionId, StringComparer.Ordinal);
        Assert.AreEqual(0, states["layeron.test.pan"].EffectiveGestures.Count);
        Assert.AreEqual(2, states[SliceInput.Pan].EffectiveGestures.Count);
    }

    [TestMethod]
    public void Plugin_commands_and_interactions_are_scoped_tracked_and_keep_overrides()
    {
        InputBindingsTestPlugin.SeenService = null;
        InputBindingsTestPlugin.Executions = 0;

        using var temp = new TempDirectory();
        using var env = new Environment(temp.SettingsPath);
        using var window = new Window();
        env.Bindings.AttachWindow(window);

        env.Plugins.Add(Descriptor("test.input", context => new InputBindingsTestPlugin(context)));
        var report = env.Plugins.LoadAll();
        Assert.IsTrue(report.Success, string.Join("; ", report.Failed.Select(failure => failure.Reason)));
        Assert.AreSame(env.Bindings, InputBindingsTestPlugin.SeenService);

        var commandId = "plugin.test.input.hello";
        var actionId = "plugin.test.input.turn";
        var contextId = "plugin.test.input.viewer";

        var command = env.Bindings.FindCommand(commandId);
        Assert.IsNotNull(command);
        Assert.AreEqual("插件命令", command.Text);
        Assert.AreEqual("Ctrl+Alt+H", env.Bindings.GetCommandShortcutText(commandId));
        Assert.IsTrue(window.InputMap.TryGetPrimaryGesture(command, out var gesture));
        Assert.AreEqual(Key.H, gesture.Key);
        Assert.IsTrue(window.CommandRouter.ExecuteAsync(command).AsTask().GetAwaiter().GetResult());
        Assert.AreEqual(1, InputBindingsTestPlugin.Executions);

        var interaction = env.Bindings.GetInteractionBindings(contextId).Single();
        Assert.AreEqual(actionId, interaction.ActionId);
        Assert.AreEqual("插件转向", interaction.Title);
        Assert.AreEqual("Alt+Wheel", interaction.EffectiveGestures.Single());
        Assert.IsTrue(env.Bindings.TryMatchInteraction(
            contextId,
            InteractionTrigger.Wheel,
            ModifierKeys.Alt,
            [],
            out var match));
        Assert.AreEqual(actionId, match.ActionId);

        // User overrides use the fully scoped ids and are applied to plugin bindings.
        env.Bindings.SetCommandBinding(commandId, ["Primary+Alt+Y"]);
        env.Bindings.SetInteractionBinding(actionId, ["Primary+Alt+Wheel"]);
        Assert.AreEqual("Ctrl+Alt+Y", env.Bindings.GetCommandShortcutText(commandId));
        Assert.IsTrue(env.Bindings.TryMatchInteraction(
            contextId,
            InteractionTrigger.Wheel,
            ModifierKeys.Control | ModifierKeys.Alt,
            [],
            out match));
        Assert.AreEqual(actionId, match.ActionId);
        env.Settings.Flush();

        // Unload removes the command handler, its input-map mapping and the interaction action,
        // while the JSON override survives for the next activation.
        Assert.IsTrue(env.Plugins.Unload("test.input"));
        Assert.IsFalse(env.Plugins.IsLoaded("test.input"));
        Assert.IsNull(env.Bindings.FindCommand(commandId));
        Assert.IsFalse(window.Commands.Contains(command));
        Assert.IsFalse(window.InputMap.TryGetPrimaryGesture(command, out _));
        Assert.AreEqual(0, env.Bindings.GetInteractionBindings(contextId).Count);

        var document = JsonNode.Parse(File.ReadAllText(temp.SettingsPath))!;
        var overrides = (JsonObject)document["sections"]!["app.keybindings"]!;
        Assert.AreEqual("Primary+Alt+Y", (string?)overrides["commands"]![commandId]![0]);
        Assert.AreEqual("Primary+Alt+Wheel", (string?)overrides["interactions"]![actionId]![0]);

        env.Plugins.Add(Descriptor("test.input", context => new InputBindingsTestPlugin(context)));
        var reloadReport = env.Plugins.LoadAll();
        Assert.IsTrue(reloadReport.Success, string.Join("; ", reloadReport.Failed.Select(failure => failure.Reason)));
        Assert.IsTrue(env.Plugins.IsLoaded("test.input"));

        var reloaded = env.Bindings.FindCommand(commandId);
        Assert.IsNotNull(reloaded);
        Assert.IsTrue(window.Commands.Contains(reloaded));
        Assert.AreEqual("Ctrl+Alt+Y", env.Bindings.GetCommandShortcutText(commandId));
        Assert.AreEqual("Primary+Alt+Wheel", env.Bindings.GetInteractionBindings(contextId).Single().EffectiveGestures.Single());
        Assert.IsTrue(env.Bindings.TryMatchInteraction(
            contextId,
            InteractionTrigger.Wheel,
            ModifierKeys.Control | ModifierKeys.Alt,
            [],
            out match));
        Assert.IsTrue(window.CommandRouter.ExecuteAsync(reloaded).AsTask().GetAwaiter().GetResult());
        Assert.AreEqual(2, InputBindingsTestPlugin.Executions);

        // A hot reload while active also removes and re-registers both contribution kinds cleanly.
        Assert.IsTrue(env.Plugins.Reload("test.input"));
        var hotReloaded = env.Bindings.FindCommand(commandId);
        Assert.IsNotNull(hotReloaded);
        Assert.IsFalse(window.Commands.Contains(reloaded));
        Assert.IsTrue(window.Commands.Contains(hotReloaded));
        Assert.AreEqual("Ctrl+Alt+Y", env.Bindings.GetCommandShortcutText(commandId));
        Assert.AreEqual(actionId, env.Bindings.GetInteractionBindings(contextId).Single().ActionId);
    }

    [TestMethod]
    public void Invalid_and_duplicate_plugin_bindings_roll_back_activation()
    {
        InputBindingsTestPlugin.SeenService = null;

        using var temp = new TempDirectory();
        using var env = new Environment(temp.SettingsPath);
        env.Plugins.Add(Descriptor("bad.input", context => new BadInputPlugin(context)));
        env.Plugins.Add(Descriptor("dup.input", context => new DuplicateInputPlugin(context)));

        var report = env.Plugins.LoadAll();
        Assert.IsFalse(report.Success);
        Assert.IsTrue(report.Failed.Any(failure => failure.PluginId == "bad.input"));
        Assert.IsTrue(report.Failed.Any(failure => failure.PluginId == "dup.input"));
        Assert.IsFalse(env.Plugins.IsLoaded("bad.input"));
        Assert.IsFalse(env.Plugins.IsLoaded("dup.input"));
        Assert.AreEqual(0, env.Bindings.GetCommandBindings().Count);
        Assert.AreEqual(0, env.Bindings.GetInteractionBindings().Count);

        var commands = env.Plugins.Points.GetPoint<CommandContribution>();
        Assert.IsNotNull(commands);
        Assert.AreEqual(0, commands.Count);
    }
}
