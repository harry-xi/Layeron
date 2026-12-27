using System.Diagnostics;
using System.Reflection;
using System.Text;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Headless;
using Layeron.App.Host;
using Layeron.App.Import;
using Layeron.App.Input;
using Layeron.App.ViewModels;
using Layeron.Big3DArray;
using Layeron.Contracts;
using Layeron.Contracts.UI;
using Layeron.Core;
using Layeron.Plugin;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Layeron.App.Test;

/// <summary>
/// Headless integration test for the legacy-project import wizard: opened as a standalone window
/// from the host, it preflights legacy files, runs the import on a background task, and opens the
/// resulting SQLite project in the main window.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class ImportWizardHeadlessTests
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
    public void File_import_wizard_preflights_legacy_project_imports_and_opens_it()
    {
        using var env = new ImportHost();
        var legacyDir = Path.Combine(env.RootDirectory, "legacy");
        Directory.CreateDirectory(legacyDir);

        var volume = new Big3DArray<byte>(4, 3, 2);
        volume[3, 2, 1] = 99;
        volume.Save(Path.Combine(legacyDir, "volume.b3d"));

        var bitmap = new Big3DBitMap(4, 3, 2);
        bitmap[2, 1, 0] = true;
        bitmap[3, 2, 1] = true;
        WriteLegacyMask(Path.Combine(legacyDir, "mask.b3m"), "Imported Mask", bitmap);

        var app = _session.Run(() =>
        {
            env.CreateAndShowMainWindow();
            env.App!.OpenImportWizard();
            return env.App;
        });

        var wizard = WaitFor(
            () => _session.Run(() => Application.Current.AllWindows.OfType<ImportWizardWindow>().SingleOrDefault()),
            "import wizard window did not open");
        Assert.AreEqual(2, _session.Run(() => Application.Current.AllWindows.Count),
            "the import wizard must be a separate top-level window");
        Assert.AreEqual("Import Legacy Project", _session.Run(() => wizard.Title));

        var sourceBox = _session.Run(() => FindDescendant<TextBox>(
            wizard, textBox => textBox.Placeholder == "Folder containing volume.b3d and .b3m masks"));
        Assert.IsNotNull(sourceBox);
        _session.Run(() => sourceBox!.Text = legacyDir);

        var next = _session.Run(() => FindButton(wizard, "Next"));
        Assert.IsNotNull(next);
        _session.Run(() => wizard.SendClick(next!.CenterInWindow()));

        var import = WaitFor(
            () => _session.Run(() => FindButton(wizard, "Import")),
            "review step did not become ready");
        Assert.IsTrue(
            _session.Run(() => FindDescendants<TextBlock>(wizard).Any(text => text.Text.Contains("4 × 3 × 2", StringComparison.Ordinal))),
            "review step should show the volume dimensions");
        Assert.IsTrue(
            _session.Run(() => FindDescendants<TextBlock>(wizard).Any(text => text.Text.Contains("Imported Mask", StringComparison.Ordinal))),
            "review step should list the legacy mask");

        var targetBox = _session.Run(() => FindDescendant<TextBox>(
            wizard, textBox => textBox.Placeholder == "Output .layeron project path"));
        Assert.IsNotNull(targetBox);
        var target = Path.Combine(env.RootDirectory, "imported.layeron");
        _session.Run(() => targetBox!.Text = target);

        _session.Run(() => wizard.SendClick(import!.CenterInWindow()));
        var open = WaitFor(
            () => _session.Run(() => FindButton(wizard, "Open Project")),
            "import did not complete");
        Assert.IsTrue(File.Exists(target), "imported project file should exist");
        Assert.IsTrue(
            _session.Run(() => FindDescendants<TextBlock>(wizard).Any(text => text.Text.Contains("imported.layeron", StringComparison.OrdinalIgnoreCase))),
            "completion step should report the imported project path");

        _session.Run(() => wizard.SendClick(open!.CenterInWindow()));
        WaitFor(
            () => _session.Run(() => Application.Current.AllWindows.Count == 1 ? app : null),
            "wizard did not close after opening the imported project");
        WaitFor(
            () => _session.Run(() => env.App!.State.Metadata is { Width: 4, Height: 3, Depth: 2 } ? env.App : null),
            "imported project was not opened in the main window");

        Assert.AreEqual(4, _session.Run(() => env.App!.State.Metadata!.Width));
        Assert.AreEqual(1, _session.Run(() => env.App!.Window.Title.Contains("imported", StringComparison.OrdinalIgnoreCase) ? 1 : 0));
    }

    private static void WriteLegacyMask(string path, string name, Big3DBitMap bitmap)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(name);
            writer.Write((byte)255);
            writer.Write((byte)0);
            writer.Write((byte)0);
            writer.Write((byte)102);
            writer.Write(true);
        }

        bitmap.SaveStream(stream);
        File.WriteAllBytes(path, stream.ToArray());
    }

    private T WaitFor<T>(Func<T?> probe, string failureMessage) where T : class
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < TimeSpan.FromSeconds(15))
        {
            _session.RunJobs();
            var value = _session.Run(probe);
            if (value is not null)
                return value;
            Thread.Sleep(10);
        }

        Assert.Fail($"Timed out: {failureMessage}");
        return null!;
    }

    private static Button? FindButton(Window window, string text) =>
        FindDescendants<Button>(window).FirstOrDefault(button => string.Equals(ButtonText(button), text, StringComparison.Ordinal));

    private static string? ButtonText(Button button)
    {
        if (button.Content is null)
            return null;
        if (button.Content is TextBlock textBlock)
            return textBlock.Text;
        var raw = button.Content.GetType()
            .GetProperty("RawText", BindingFlags.Instance | BindingFlags.Public)?
            .GetValue(button.Content) as string;
        return raw?.TrimStart('_');
    }

    private static T? FindDescendant<T>(Element root, Func<T, bool>? predicate = null)
        where T : Element
    {
        T? found = null;
        VisualTree.Visit(root, element =>
        {
            if (found is null && element is T typed && (predicate is null || predicate(typed)))
                found = typed;
        });
        return found;
    }

    private static List<T> FindDescendants<T>(Element root) where T : Element
    {
        var found = new List<T>();
        VisualTree.Visit(root, element =>
        {
            if (element is T typed)
                found.Add(typed);
        });
        return found;
    }

    private sealed class ImportHost : IDisposable
    {
        private readonly AppLog _log = new();
        private readonly SettingsService _settings;
        private readonly SessionService _sessionService = new();
        private readonly PluginManager _plugins;
        private readonly InputBindingService _inputBindings;
        private readonly SliceViewerState _state;

        public ImportHost()
        {
            RootDirectory = Path.Combine(Path.GetTempPath(), "layeron-import-headless-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(RootDirectory);
            _settings = new SettingsService(Path.Combine(RootDirectory, "settings.json"), warn: _log.Warn);
            VolumeService = new VolumeService();
            _state = new SliceViewerState(VolumeService);

            _plugins = new PluginManager(_log);
            _plugins.DefineRootContract<ISessionService>(_sessionService, displayName: "Session");
            _plugins.DefineRootContract<IVolumeService>(VolumeService, displayName: "Volume");
            _plugins.DefineRootContract<ISettingsService>(_settings, displayName: "Settings");
            _plugins.Points.DefinePoint<SettingsPageContribution>(displayName: "Settings pages", cardinality: ExtensionPointCardinality.Many);
            _plugins.Points.DefinePoint<CommandContribution>(displayName: "Commands", cardinality: ExtensionPointCardinality.Many);
            _plugins.Points.DefinePoint<InteractionBindingContribution>(displayName: "Interaction actions", cardinality: ExtensionPointCardinality.Many);
            _inputBindings = new InputBindingService(_settings, _plugins, _log);
            _plugins.DefineRootContract<IInputBindingsService>(_inputBindings, displayName: "Input");
        }

        public string RootDirectory { get; }

        public MainWindow? App { get; private set; }

        public VolumeService VolumeService { get; }

        public void CreateAndShowMainWindow()
        {
            App = new MainWindow(_sessionService, VolumeService, _settings, _inputBindings, _state, _plugins, _log);
            App.Window.Show();
        }

        public void Dispose()
        {
            if (_session is not null && App is not null)
            {
                try
                {
                    _session.Run(() => App.Window.Close());
                    _session.RunJobs();
                }
                catch (InvalidOperationException)
                {
                }

                App = null;
            }

            _inputBindings.Dispose();
            _state.Dispose();
            _plugins.Dispose();
            _settings.Dispose();
            try
            {
                Directory.Delete(RootDirectory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
