using System.Diagnostics;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Headless;
using Layeron.App.Controls;
using Layeron.App.Host;
using Layeron.App.Input;
using Layeron.App.ViewModels;
using Layeron.Big3DArray;
using Layeron.Contracts;
using Layeron.Contracts.UI;
using Layeron.Core;
using Layeron.Core.Masks;
using Layeron.Plugin;
using Layeron.Storage.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Layeron.App.Test;

/// <summary>
/// Headless integration test for mask overlay rendering: a visible loaded mask with a coloured
/// alpha must tint the rendered slice, and hiding it must return the slice to the bare grayscale.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class MaskOverlayHeadlessTests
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
    public void Visible_mask_overlays_slice_and_hiding_it_restores_grayscale()
    {
        using var env = new OverlayHost();
        var projectPath = env.CreateProjectWithMask();

        var app = _session.Run(() =>
        {
            env.CreateAndShowMainWindow();
            return env.App!;
        });

        _session.Run(() => app.OpenProjectAsync(projectPath));
        WaitFor(
            () => _session.Run(() => app.State.Metadata is not null ? new object() : null),
            "project did not open");
        var mask = WaitFor(
            () => _session.Run(() => env.MaskService.Masks.FirstOrDefault()),
            "mask metadata did not load");

        var axial = _session.Run(() =>
            FindDescendants<SliceViewControl>(app.Window)
                .Single(view => view.Orientation == SliceOrientation.Axial));

        var overlayPixel = WaitForPixel(
            app,
            axial,
            pixel => pixel.R > pixel.G + 40 && pixel.R > 140,
            "visible red mask did not tint the axial slice");

        // Toggling the mask off must repaint the slice without the tint.
        var hideTask = _session.Run(() => env.MaskService.SetVisibleAsync(mask.Id, false));
        WaitFor(() => _session.Run(() => hideTask.IsCompleted ? new object() : null), "mask visibility update did not finish");
        WaitForPixel(
            app,
            axial,
            pixel => Math.Abs(pixel.R - pixel.G) <= 2 && Math.Abs(pixel.G - pixel.B) <= 2,
            "hiding the mask did not restore grayscale");
        Assert.IsTrue(overlayPixel.R > 140);
    }

    private Pixel WaitForPixel(
        MainWindow app,
        SliceViewControl view,
        Func<Pixel, bool> predicate,
        string failureMessage)
    {
        var stopwatch = Stopwatch.StartNew();
        var last = default(Pixel);
        while (stopwatch.Elapsed < TimeSpan.FromSeconds(10))
        {
            _session.RunJobs();
            _session.Run(() => app.Window.InvalidateVisual());
            _session.RunJobs();
            var frame = _session.Run(() => app.Window.CaptureFrame());
            var center = _session.Run(() => view.CenterInWindow());
            var raw = _session.Run(() => frame.GetPixel((int)center.X, (int)center.Y));
            last = new Pixel(Convert.ToInt32(raw.R), Convert.ToInt32(raw.G), Convert.ToInt32(raw.B));
            if (predicate(last))
                return last;
            Thread.Sleep(10);
        }

        Assert.Fail($"{failureMessage}; last pixel was {last}");
        return last;
    }

    private readonly record struct Pixel(int R, int G, int B);

    private static T WaitFor<T>(Func<T?> probe, string failureMessage) where T : class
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

    private sealed class OverlayHost : IDisposable
    {
        private readonly AppLog _log = new();
        private readonly SettingsService _settings;
        private readonly SessionService _sessionService = new();
        private readonly PluginManager _plugins;
        private readonly InputBindingService _inputBindings;
        private readonly SliceViewerState _state;

        public OverlayHost()
        {
            RootDirectory = Path.Combine(Path.GetTempPath(), "layeron-overlay-headless-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(RootDirectory);
            _settings = new SettingsService(Path.Combine(RootDirectory, "settings.json"), warn: _log.Warn);
            VolumeService = new VolumeService();
            MaskService = new MaskService();
            _state = new SliceViewerState(VolumeService);

            _plugins = new PluginManager(_log);
            _plugins.DefineRootContract<ISessionService>(_sessionService, displayName: "Session");
            _plugins.DefineRootContract<IVolumeService>(VolumeService, displayName: "Volume");
            _plugins.DefineRootContract<IMaskService>(MaskService, displayName: "Masks");
            _plugins.DefineRootContract<ISettingsService>(_settings, displayName: "Settings");
            _plugins.Points.DefinePoint<SettingsPageContribution>(displayName: "Settings pages", cardinality: ExtensionPointCardinality.Many);
            _plugins.Points.DefinePoint<CommandContribution>(displayName: "Commands", cardinality: ExtensionPointCardinality.Many);
            _plugins.Points.DefinePoint<InteractionBindingContribution>(displayName: "Interaction actions", cardinality: ExtensionPointCardinality.Many);
            _inputBindings = new InputBindingService(_settings, _plugins, _log);
            _plugins.DefineRootContract<IInputBindingsService>(_inputBindings, displayName: "Input");
        }

        public string RootDirectory { get; }

        public VolumeService VolumeService { get; }

        public MaskService MaskService { get; }

        public MainWindow? App { get; private set; }

        public string CreateProjectWithMask()
        {
            var path = Path.Combine(RootDirectory, "overlay.layeron");
            var volume = new Big3DArray<byte>(16, 16, 16);
            volume.Fill((_, _, _) => 128);
            var metadata = new VolumeMetadata(
                volume.X, volume.Y, volume.Z, PixelElementType.Byte, new PhysicalSpacing(1, 1, 1), "px");
            SqliteProjectWriter.CreateVolumeProject(path, volume, metadata);

            var bitmap = new Big3DBitMap(16, 16, 16);
            var allTrue = new bool[ReadonlyBig3DArray.BlockVolumeElements];
            Array.Fill(allTrue, true);
            bitmap.SetBlock(0, 0, 0, allTrue);

            using var project = SqliteProject.OpenReadWrite(path);
            var record = project.CreateMask("Overlay", unchecked((int)0x80FF0000), visible: true);
            project.SaveMaskBlocks(record.Id, [0], bitmap);
            return path;
        }

        public void CreateAndShowMainWindow()
        {
            App = new MainWindow(
                _sessionService,
                VolumeService,
                _settings,
                _inputBindings,
                _state,
                _plugins,
                _log,
                maskService: MaskService);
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

            MaskService.Dispose();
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
