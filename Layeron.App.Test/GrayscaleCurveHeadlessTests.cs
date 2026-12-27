using System.Diagnostics;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Headless;
using Aprillz.MewUI.MewDock;
using Layeron.App;
using Layeron.App.Host;
using Layeron.App.Input;
using Layeron.App.Tools;
using Layeron.App.ViewModels;
using Layeron.Big3DArray;
using Layeron.Contracts;
using Layeron.Contracts.UI;
using Layeron.Core;
using Layeron.Plugin;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Layeron.App.Test;

/// <summary>
/// Real MewUI interaction tests for the grayscale curve dock tool window, driven through the
/// headless host (no foreground window). Pointer and keyboard input goes through the same
/// WindowInputRouter entry points as the platform backends and frames are rendered offscreen.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class GrayscaleCurveHeadlessTests
{
    private const double PlotInset = 6;
    private const double MaxPlotHeight = 220;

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
    public void Dock_tool_window_draws_histogram_and_edits_monotonic_curve_with_pointer_and_keyboard()
    {
        using var env = CreateHostWithVolume();
        var volume = env.Volume;

        var app = _session.Run(() =>
        {
            env.CreateAndShowMainWindow();
            env.App!.OpenCurveEditor();
            return env.App;
        });

        var view = WaitForCurveView(app);
        _session.RunJobs();

        var docking = _session.Run(() => FindDescendant<DockingManager>(app.Window)!);
        Assert.IsNotNull(docking);
        var paneCount = _session.Run(() => docking.Panes.Count(p => p.Component == "curve.editor"));
        Assert.AreEqual(1, paneCount);
        var pane = _session.Run(() => docking.Panes.Single(p => p.Component == "curve.editor"));
        Assert.AreEqual("Grayscale Mapping Curve", pane.Title);
        Assert.AreEqual(DockEdge.Right, pane.Edge);
        Assert.AreEqual(1, _session.Run(() => Application.Current.AllWindows.Count),
            "the curve editor must be a dock tool window, not a separate top-level window");

        Assert.IsNotNull(view.Editor.Histogram);
        var voxelCount = (long)volume.X * volume.Y * volume.Z;
        Assert.AreEqual(256, view.Editor.Histogram!.Count);
        Assert.AreEqual(voxelCount, view.Editor.Histogram.Sum());
        Assert.AreEqual(voxelCount, view.Editor.Histogram[128]);

        // The gray histogram is rendered as the plot background and the plot is landscape.
        _session.Run(() => app.Window.InvalidateVisual());
        _session.RunJobs();
        _session.RunJobs();
        var frame = _session.Run(() => app.Window.CaptureFrame());
        var editorBounds = _session.Run(() => view.Editor.Bounds);
        Assert.IsTrue(editorBounds.Width > 80, $"unexpected narrow editor: {editorBounds}");
        var plotX = editorBounds.X + PlotInset;
        var plotY = editorBounds.Y + PlotInset;
        var plotWidth = editorBounds.Width - PlotInset * 2;
        var plotHeight = Math.Min(editorBounds.Height - PlotInset * 2, MaxPlotHeight);
        Assert.IsTrue(plotWidth > plotHeight, $"plot must be wider than tall: {plotWidth:0.0} x {plotHeight:0.0}");
        Assert.IsTrue(plotHeight <= plotWidth * 0.64 + 0.5, "plot height must stay proportional to its width");

        var sampleY = (int)Math.Round(plotY + plotHeight * 0.35);
        var histogramColumns = (int)Math.Floor(plotWidth);
        var barColumn = (int)(128L * histogramColumns / 256);
        var barPixel = frame.GetPixel((int)plotX + barColumn, sampleY);
        var emptyPixel = frame.GetPixel((int)Math.Round(plotX + plotWidth * 0.20), sampleY);
        Assert.IsTrue(Math.Abs(barPixel.R - emptyPixel.R) > 20,
            $"histogram bar {barPixel} should contrast with the empty plot background {emptyPixel}");

        // Control row only carries the essential controls: curve enable toggle + two presets.
        var toggle = _session.Run(() => FindDescendant<ToggleButton>(view)!);
        Assert.IsNotNull(toggle);
        Assert.IsTrue(_session.Run(() => view.Model.Points.Count) == 6);
        _session.Run(() => app.Window.SendClick(toggle.CenterInWindow()));
        Assert.IsFalse(_session.Run(() => env.State.CurveMode));
        _session.Run(() => app.Window.SendClick(toggle.CenterInWindow()));
        Assert.IsTrue(_session.Run(() => env.State.CurveMode));

        Point ToWindow(double normalizedX, double normalizedY) => new(
            plotX + normalizedX * plotWidth,
            plotY + (1.0 - normalizedY) * plotHeight);

        // Drag the middle point; the shared state (and therefore every slice view) updates.
        var from = ToWindow(0.35, 0.18);
        var to = ToWindow(0.42, 0.60);
        _session.Run(() => app.Window.SendMouseMove(from));
        _session.Run(() => app.Window.SendMouseDown(from));
        _session.Run(() => app.Window.SendMouseMove(new Point((from.X + to.X) * 0.5, (from.Y + to.Y) * 0.5)));
        Assert.IsTrue(_session.Run(() => view.Model.IsDragging));
        _session.Run(() => app.Window.SendMouseMove(to));
        _session.Run(() => app.Window.SendMouseUp(to));
        _session.RunJobs();

        var moved = _session.Run(() => env.State.Curve.Points[2]);
        Assert.AreEqual(0.42, moved.X, 0.003);
        Assert.AreEqual(0.60, moved.Y, 0.003);
        Assert.IsFalse(_session.Run(() => view.Model.IsDragging));
        Assert.AreEqual(2, _session.Run(() => view.Model.SelectedIndex));

        // Arrow keys nudge the selected point; Shift uses the larger step.
        _session.Run(() => app.Window.SendKeyPress(Key.Right));
        Assert.AreEqual(moved.X + 0.005, _session.Run(() => env.State.Curve.Points[2].X), 1e-9);
        _session.Run(() => app.Window.SendKeyPress(Key.Up, ModifierKeys.Shift));
        Assert.AreEqual(moved.Y + 0.02, _session.Run(() => env.State.Curve.Points[2].Y), 1e-9);

        // Monotonic constraint: point 2 cannot rise above the next point (Y = 0.62).
        _session.Run(() => app.Window.SendMouseMove(to));
        _session.Run(() => app.Window.SendMouseDown(to));
        var aboveNeighbor = ToWindow(0.45, 0.98);
        _session.Run(() => app.Window.SendMouseMove(aboveNeighbor));
        _session.Run(() => app.Window.SendMouseUp(aboveNeighbor));
        _session.RunJobs();
        var clamped = _session.Run(() => env.State.Curve.Points[2]);
        var pointsAfterClamp = _session.Run(() => env.State.Curve.Points.ToArray());
        Assert.AreEqual(pointsAfterClamp[3].Y, clamped.Y, 1e-12);
        for (var i = 1; i < pointsAfterClamp.Length; i++)
            Assert.IsTrue(pointsAfterClamp[i].Y >= pointsAfterClamp[i - 1].Y, $"non-monotonic point {i}");

        // Delete removes the selected interior point.
        _session.Run(() => app.Window.SendKeyPress(Key.Delete));
        _session.RunJobs();
        Assert.AreEqual(5, _session.Run(() => env.State.Curve.Points.Count));

        // Escape cancels an in-progress drag and restores the curve from before the press.
        var beforeEscape = _session.Run(() => env.State.Curve.Points.ToArray());
        var cancelFrom = ToWindow(beforeEscape[3].X, beforeEscape[3].Y);
        var cancelTo = ToWindow(beforeEscape[3].X, 0.75);
        _session.Run(() => app.Window.SendMouseMove(cancelFrom));
        _session.Run(() => app.Window.SendMouseDown(cancelFrom));
        _session.Run(() => app.Window.SendMouseMove(cancelTo));
        Assert.IsTrue(_session.Run(() => view.Model.IsDragging));
        Assert.AreNotEqual(beforeEscape[3].Y, _session.Run(() => env.State.Curve.Points[3].Y));
        _session.Run(() => app.Window.SendKeyPress(Key.Escape));
        _session.Run(() => app.Window.SendMouseUp(cancelTo));
        _session.RunJobs();
        Assert.IsFalse(_session.Run(() => view.Model.IsDragging));
        CollectionAssert.AreEqual(beforeEscape.ToList(), _session.Run(() => env.State.Curve.Points.ToList()));

        // Clicking on a segment inserts a point on the existing mapping, leaving it unchanged.
        var beforePoints = _session.Run(() => env.State.Curve.Points.ToArray());
        var sampleXs = new[] { 0.05, 0.2, 0.42, 0.6, 0.9 };
        var beforeValues = _session.Run(() => sampleXs.Select(x => env.State.Curve.Evaluate(x)).ToArray());
        var a = ToWindow(beforePoints[1].X, beforePoints[1].Y);
        var b = ToWindow(beforePoints[2].X, beforePoints[2].Y);
        var midpoint = new Point((a.X + b.X) * 0.5, (a.Y + b.Y) * 0.5);
        _session.Run(() => app.Window.SendClick(midpoint));
        _session.RunJobs();
        Assert.AreEqual(beforePoints.Length + 1, _session.Run(() => env.State.Curve.Points.Count));
        var inserted = _session.Run(() => env.State.Curve.Points.ToArray());
        Assert.IsTrue(inserted[2].X > beforePoints[1].X && inserted[2].X < beforePoints[2].X);
        var afterValues = _session.Run(() => sampleXs.Select(x => env.State.Curve.Evaluate(x)).ToArray());
        for (var i = 0; i < sampleXs.Length; i++)
            Assert.AreEqual(beforeValues[i], afterValues[i], 1e-9, $"mapping changed at {sampleXs[i]}");

        // Right click removes an interior point; endpoints remain protected.
        var insertedCenter = ToWindow(inserted[2].X, inserted[2].Y);
        _session.Run(() => app.Window.SendClick(insertedCenter, MouseButton.Right));
        _session.RunJobs();
        Assert.AreEqual(beforePoints.Length, _session.Run(() => env.State.Curve.Points.Count));
        var endpoints = _session.Run(() => env.State.Curve.Points.ToArray());
        _session.Run(() => app.Window.SendClick(ToWindow(endpoints[0].X, endpoints[0].Y), MouseButton.Right));
        _session.Run(() => app.Window.SendClick(ToWindow(endpoints[^1].X, endpoints[^1].Y), MouseButton.Right));
        Assert.AreEqual(beforePoints.Length, _session.Run(() => env.State.Curve.Points.Count));

        // Double click in empty plot space inserts a point on the curve at that X.
        _session.Run(() => app.Window.SendDoubleClick(ToWindow(0.62, 0.2)));
        _session.RunJobs();
        Assert.AreEqual(beforePoints.Length + 1, _session.Run(() => env.State.Curve.Points.Count));

        // Preset buttons reapply complete curves to the shared state (content order: linear, default).
        var presetButtons = _session.Run(() => FindDescendants<Button>(view));
        Assert.AreEqual(2, presetButtons.Count);
        _session.Run(() => app.Window.SendClick(presetButtons[1].CenterInWindow()));
        _session.RunJobs();
        Assert.AreEqual(DisplayCurve.Default.Points.Count, _session.Run(() => env.State.Curve.Points.Count));
        Assert.AreEqual(DisplayCurve.Default.Evaluate(0.45), _session.Run(() => env.State.Curve.Evaluate(0.45)), 1e-12);

        _session.Run(() => app.Window.SendClick(presetButtons[0].CenterInWindow()));
        _session.RunJobs();
        Assert.AreEqual(2, _session.Run(() => env.State.Curve.Points.Count));
        Assert.AreEqual(0.3, _session.Run(() => env.State.Curve.Evaluate(0.3)), 1e-12);

        // External state changes refresh the open editor.
        _session.Run(() => env.State.SetCurve(DisplayCurve.Default));
        _session.RunJobs();
        Assert.AreEqual(DisplayCurve.Default.Points.Count, _session.Run(() => view.Model.Points.Count));
        Assert.AreEqual(-1, _session.Run(() => view.Model.SelectedIndex));

        // Closing the dock pane and invoking the command again re-hosts the same tool window.
        _session.Run(() => pane.Close());
        _session.RunJobs();
        Assert.AreEqual(0, _session.Run(() => docking.Panes.Count(p => p.Component == "curve.editor")));
        _session.Run(() => app.OpenCurveEditor());
        _session.RunJobs();
        Assert.AreEqual(1, _session.Run(() => docking.Panes.Count(p => p.Component == "curve.editor")));
        Assert.AreEqual(1, _session.Run(() => Application.Current.AllWindows.Count));
        Assert.IsTrue(_session.Run(() => view.Editor.Histogram is not null));

        _session.Run(() => app.OpenCurveEditor());
        Assert.AreEqual(1, _session.Run(() => docking.Panes.Count(p => p.Component == "curve.editor")));
    }

    [TestMethod]
    public void Curve_editor_responds_to_available_size_with_landscape_plot_and_height_limit()
    {
        using var env = CreateHostWithVolume();

        var host = _session.Run(() =>
        {
            var view = new GrayscaleCurveView(env.State, env.VolumeService, null);
            var window = new Window
            {
                Title = "curve-size",
                WindowSize = WindowSize.Resizable(240, 600, minWidth: 160, minHeight: 100),
                Content = new Border { Padding = new Thickness(8), Child = view },
            };
            window.Show();
            return (Window: window, View: view);
        });

        WaitForHistogram(host.View);
        _session.RunJobs();

        const double gap = 6.0;
        Rect NarrowBounds() => _session.Run(() => host.View.Editor.Bounds);
        (Rect[] Buttons, Rect Editor, Rect View) Snapshot() => _session.Run(() =>
        {
            var toggle = FindDescendant<ToggleButton>(host.View)!;
            var textButtons = FindDescendants<Button>(host.View);
            return (
                new[] { toggle.Bounds, textButtons[0].Bounds, textButtons[1].Bounds },
                host.View.Editor.Bounds,
                host.View.Bounds);
        });

        var narrow = NarrowBounds();
        Assert.IsTrue(narrow.Width > 100, $"narrow bounds: {narrow}");
        var narrowPlotWidth = narrow.Width - PlotInset * 2;
        var narrowPlotHeight = Math.Min(narrow.Height - PlotInset * 2, MaxPlotHeight);
        Assert.IsTrue(narrowPlotHeight > 20, $"narrow plot height: {narrowPlotHeight}");
        Assert.IsTrue(narrowPlotWidth > narrowPlotHeight,
            $"narrow layout must keep a landscape plot: {narrowPlotWidth:0.0} x {narrowPlotHeight:0.0}");
        Assert.IsTrue(narrowPlotHeight <= narrowPlotWidth * 0.64 + 0.5,
            $"narrow plot height must follow width: {narrowPlotWidth:0.0} x {narrowPlotHeight:0.0}");

        // Widen the host: the plot follows the width and caps its height.
        _session.Run(() => host.Window.WindowSize = WindowSize.Resizable(720, 600, minWidth: 160, minHeight: 100));
        _session.RunJobs();
        var wide = NarrowBounds();
        Assert.IsTrue(wide.Width > narrow.Width + 100, $"editor should widen with the host: {narrow.Width} -> {wide.Width}");
        var widePlotWidth = wide.Width - PlotInset * 2;
        var widePlotHeight = Math.Min(wide.Height - PlotInset * 2, MaxPlotHeight);
        Assert.IsTrue(widePlotWidth > widePlotHeight, $"wide plot must stay landscape: {widePlotWidth:0.0} x {widePlotHeight:0.0}");
        Assert.IsTrue(widePlotHeight > narrowPlotHeight, "plot height should grow with width until its cap");
        Assert.IsTrue(widePlotHeight <= MaxPlotHeight + 0.5, $"plot height must be capped: {widePlotHeight:0.0}");
        Assert.IsTrue(wide.Height <= MaxPlotHeight + PlotInset * 2 + 0.5);

        // Normal aspect ratio: three equal buttons in one row with one uniform gap everywhere.
        var horizontal = Snapshot();
        var hb = horizontal.Buttons;
        for (var i = 1; i < hb.Length; i++)
        {
            Assert.AreEqual(hb[0].Top, hb[i].Top, 1.1, "controls should share one row");
            Assert.AreEqual(hb[0].Height, hb[i].Height, 1.1, "controls should share one height");
            Assert.AreEqual(hb[0].Width, hb[i].Width, 1.1, "controls should share one width");
        }
        Assert.AreEqual(gap, hb[1].Left - hb[0].Right, 1.1, "first horizontal button gap");
        Assert.AreEqual(gap, hb[2].Left - hb[1].Right, 1.1, "second horizontal button gap");
        Assert.AreEqual(gap, hb[0].Left - horizontal.View.Left, 1.1, "left edge gap");
        Assert.AreEqual(gap, hb[0].Top - horizontal.View.Top, 1.1, "top edge gap");
        Assert.AreEqual(gap, horizontal.Editor.Left - horizontal.View.Left, 1.1, "editor left gap");
        Assert.AreEqual(gap, horizontal.Editor.Top - hb[0].Bottom, 1.1, "gap between controls and plot");
        Assert.AreEqual(gap, horizontal.View.Right - horizontal.Editor.Right, 1.1, "editor right gap");

        // Wide and short (height / width < 1:4): buttons stack vertically on the left, plot on the right.
        _session.Run(() => host.Window.WindowSize = WindowSize.Resizable(720, 130, minWidth: 160, minHeight: 100));
        _session.RunJobs();
        var vertical = Snapshot();
        var vb = vertical.Buttons;
        for (var i = 1; i < vb.Length; i++)
        {
            Assert.AreEqual(vb[0].Left, vb[i].Left, 1.1, "stacked controls should share one column");
            Assert.AreEqual(vb[0].Width, vb[i].Width, 1.1, "stacked controls should share one width");
            Assert.IsTrue(vb[i].Top > vb[i - 1].Bottom, "stacked controls should progress downward");
            Assert.AreEqual(gap, vb[i].Top - vb[i - 1].Bottom, 1.1, "vertical button gap");
        }
        Assert.AreEqual(gap, vb[0].Left - vertical.View.Left, 1.1, "stacked left edge gap");
        Assert.AreEqual(gap, vb[0].Top - vertical.View.Top, 1.1, "stacked top edge gap");
        Assert.AreEqual(gap, vertical.Editor.Left - vb[0].Right, 1.1, "gap between stacked controls and plot");
        Assert.AreEqual(gap, vertical.Editor.Top - vertical.View.Top, 1.1, "stacked plot top gap");
        Assert.AreEqual(gap, vertical.View.Right - vertical.Editor.Right, 1.1, "stacked plot right gap");
        Assert.IsTrue(vertical.Editor.Width > vb[0].Width * 3, "plot should take the remaining width beside the stacked controls");

        var shortBounds = vertical.Editor;
        Assert.IsTrue(shortBounds.Height < wide.Height, $"editor should shrink with the host: {wide.Height} -> {shortBounds.Height}");
        Assert.IsTrue(shortBounds.Height > 20, $"editor must remain usable: {shortBounds.Height}");

        // Returning to a normal aspect ratio restores the horizontal button row.
        _session.Run(() => host.Window.WindowSize = WindowSize.Resizable(720, 600, minWidth: 160, minHeight: 100));
        _session.RunJobs();
        var restored = Snapshot().Buttons;
        Assert.AreEqual(restored[0].Top, restored[1].Top, 1.1, "controls should return to one row");
        Assert.AreEqual(restored[1].Top, restored[2].Top, 1.1, "controls should return to one row");

        _session.Run(() => host.Window.Close());
        _session.RunJobs();
        Assert.AreEqual(0, _session.Run(() => Application.Current.AllWindows.Count));
    }

    private MainWindowHost CreateHostWithVolume(byte value = 128)
    {
        var host = new MainWindowHost();
        var volume = new Big3DArray<byte>(32, 24, 16);
        volume.Fill((_, _, _) => value);
        host.SetVolume(volume);
        return host;
    }

    private GrayscaleCurveView WaitForCurveView(MainWindow app)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < TimeSpan.FromSeconds(10))
        {
            _session.RunJobs();
            var view = _session.Run(() => FindDescendant<GrayscaleCurveView>(app.Window));
            if (view is not null && _session.Run(() => view.Editor.Histogram is not null))
                return view;
            Thread.Sleep(5);
        }

        Assert.Fail("Timed out waiting for the curve tool view and its histogram.");
        return null!;
    }

    private static void WaitForHistogram(GrayscaleCurveView view)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < TimeSpan.FromSeconds(10))
        {
            _session.RunJobs();
            if (_session.Run(() => view.Editor.Histogram is not null))
                return;
            Thread.Sleep(5);
        }

        Assert.Fail("Timed out waiting for the background volume histogram.");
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

    private static List<T> FindDescendants<T>(Element root)
        where T : Element
    {
        var found = new List<T>();
        VisualTree.Visit(root, element =>
        {
            if (element is T typed)
                found.Add(typed);
        });
        return found;
    }

    /// <summary>Owns the real MainWindow services used by a headless integration test.</summary>
    private sealed class MainWindowHost : IDisposable
    {
        private readonly string _tempDirectory;
        private readonly AppLog _log = new();
        private readonly SettingsService _settings;
        private readonly SessionService _sessionService = new();
        private readonly PluginManager _plugins;
        private readonly InputBindingService _inputBindings;
        private readonly SliceViewerState _state;

        public MainWindowHost()
        {
            _tempDirectory = Path.Combine(Path.GetTempPath(), "layeron-curve-headless-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDirectory);
            _settings = new SettingsService(Path.Combine(_tempDirectory, "settings.json"), warn: _log.Warn);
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

        public MainWindow? App { get; private set; }

        public VolumeService VolumeService { get; }

        public SliceViewerState State => _state;

        public Big3DArray<byte> _currentVolume = null!;

        public Big3DArray<byte> Volume => _currentVolume;

        public void SetVolume(Big3DArray<byte> volume)
        {
            _currentVolume = volume;
            VolumeService.SetVolume(
                volume,
                new VolumeMetadata(volume.X, volume.Y, volume.Z, PixelElementType.Byte, new PhysicalSpacing(1, 1, 1), "px"));
        }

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
                Directory.Delete(_tempDirectory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}

