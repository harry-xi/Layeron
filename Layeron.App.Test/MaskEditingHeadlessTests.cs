using System.Diagnostics;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Headless;
using Layeron.App.Controls;
using Layeron.App.Host;
using Layeron.App.Input;
using Layeron.App.Settings;
using Layeron.App.Tools.Editing;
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

[TestClass]
[DoNotParallelize]
public sealed class MaskEditingHeadlessTests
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
    public void Threshold_window_previews_always_and_creates_undoable_new_mask()
    {
        using var env = new EditingHost();
        var path = env.CreateProject((x, _, _) => x < 8 ? (byte)100 : (byte)200);
        var app = _session.Run(() =>
        {
            env.CreateAndShowMainWindow();
            return env.App!;
        });
        _session.Run(() => app.OpenProjectAsync(path));
        WaitFor(() => _session.Run(() => app.State.Volume is not null ? new object() : null), "project did not open");

        _session.Run(() => app.OpenThresholdWindow());
        var window = WaitFor(() => _session.Run(() => app.ThresholdWindow), "threshold window did not open");
        Assert.IsTrue(_session.Run(() => window.IsToolWindow));
        Assert.IsTrue(_session.Run(() => window.ShowActivated));
        Assert.IsFalse(_session.Run(() => window.ShowInTaskbar));
        Assert.AreSame(_session.Run(() => app.Window), _session.Run(() => window.Owner));

        var model = _session.Run(() => app.ThresholdModel!);
        WaitFor(() => _session.Run(() => !model.IsBusy && model.SlicePreviews is not null ? model.SlicePreviews : null), "initial threshold preview did not finish");

        _session.Run(() => model.SetRange(90, 110));
        var previews = WaitFor(() => _session.Run(() =>
        {
            if (model.IsBusy || model.SlicePreviews is not { Count: 3 } items)
                return null;
            var z = app.State.Z;
            var xy = items.FirstOrDefault(item => item.Plane == SlicePlane.XY && item.Index == z);
            return xy is not null && !xy.Region[2, 12] ? items : null;
        }), "threshold preview did not update");
        var currentZ = _session.Run(() => app.State.Z);
        var preview = _session.Run(() => previews.Single(item => item.Plane == SlicePlane.XY && item.Index == currentZ).Region);
        Assert.IsTrue(_session.Run(() => preview[2, 2]));
        Assert.IsFalse(_session.Run(() => preview[2, 12]));

        // The always-on preview follows the current slice and only carries the three displayed planes.
        _session.Run(() => app.State.MoveSlice(SliceOrientation.Axial, -1));
        var movedZ = _session.Run(() => app.State.Z);
        var moved = WaitFor(() => _session.Run(() =>
            !model.IsBusy && model.SlicePreviews is { Count: 3 } items &&
            items.Any(item => item.Plane == SlicePlane.XY && item.Index == movedZ)
                ? items
                : null), "threshold preview did not follow the current slice");
        Assert.IsTrue(_session.Run(() => moved.All(item =>
            (item.Plane == SlicePlane.XY && item.Index == movedZ) ||
            (item.Plane == SlicePlane.XZ && item.Index == app.State.Y) ||
            (item.Plane == SlicePlane.YZ && item.Index == app.State.X))));

        var confirmed = _session.RunAsync(() => model.ConfirmAsync()).GetAwaiter().GetResult();
        Assert.IsTrue(confirmed);
        WaitFor(() => _session.Run(() => env.MaskService.Masks.Count == 1 ? env.MaskService.Masks[0] : null), "threshold mask was not created");
        var mask = _session.Run(() => env.MaskService.Masks.Single());
        var bitmap = _session.RunAsync(() => env.MaskService.GetBitmapAsync(mask.Id)).GetAwaiter().GetResult();
        Assert.IsTrue(_session.Run(() => bitmap[2, 2, 0]));
        Assert.IsFalse(_session.Run(() => bitmap[12, 2, 0]));

        var undone = _session.RunAsync(() => app.MaskEditing.UndoAsync()).GetAwaiter().GetResult();
        Assert.IsTrue(undone);
        Assert.AreEqual(0, _session.Run(() => env.MaskService.Masks.Count));
        var redone = _session.RunAsync(() => app.MaskEditing.RedoAsync()).GetAwaiter().GetResult();
        Assert.IsTrue(redone);
        Assert.AreEqual(1, _session.Run(() => env.MaskService.Masks.Count));

        _session.Run(() => window.Close());
        _session.RunJobs();
    }

    [TestMethod]
    public void Global_grow_window_unions_free_seeds_live_and_creates_new_mask()
    {
        using var env = new EditingHost();
        var path = env.CreateProject((x, y, _) =>
            (x is >= 1 and <= 2 && y is >= 1 and <= 2) || (x == 12 && y == 12) ? (byte)200 : (byte)0);
        var app = _session.Run(() =>
        {
            env.CreateAndShowMainWindow();
            return env.App!;
        });
        _session.Run(() => app.OpenProjectAsync(path));
        WaitFor(() => _session.Run(() => app.State.Volume is not null ? new object() : null), "project did not open");

        _session.Run(() => app.OpenGlobalGrowWindow());
        var window = WaitFor(() => _session.Run(() => app.GlobalGrowWindow), "global grow window did not open");
        Assert.IsTrue(_session.Run(() => window.IsToolWindow));
        Assert.IsTrue(_session.Run(() => window.ShowActivated));
        var model = _session.Run(() => app.GlobalGrowModel!);

        _session.Run(() => model.AddSeed(SlicePlane.XY, 0, 1, 1));
        var one = WaitFor(() => _session.Run(() => !model.IsBusy && model.Preview is not null ? model.Preview : null), "first seed preview did not finish");
        Assert.IsTrue(_session.Run(() => one[1, 1, 0]));
        Assert.IsFalse(_session.Run(() => one[12, 12, 0]));

        _session.Run(() => model.AddSeed(SlicePlane.XY, 0, 12, 12));
        var two = WaitFor(() => _session.Run(() => !model.IsBusy && model.Preview is not null && model.Seeds.Count == 2 && model.Preview[12, 12, 0] ? model.Preview : null), "union preview did not include second seed");
        Assert.IsTrue(_session.Run(() => two[1, 1, 0]));
        Assert.IsTrue(_session.Run(() => two[12, 12, 0]));
        Assert.AreEqual(2, _session.Run(() => model.Seeds.Count));

        _session.Run(() => model.RemoveSeed(model.Seeds[0]));
        var afterRemove = WaitFor(() => _session.Run(() => !model.IsBusy && model.Preview is not null && !model.Preview[1, 1, 0] && model.Preview[12, 12, 0] ? model.Preview : null), "removing first seed did not recompute union");
        Assert.IsTrue(_session.Run(() => afterRemove[12, 12, 0]));

        var confirmed = _session.RunAsync(() => model.ConfirmAsync()).GetAwaiter().GetResult();
        Assert.IsTrue(confirmed);
        WaitFor(() => _session.Run(() => env.MaskService.Masks.Count == 1 ? env.MaskService.Masks[0] : null), "global grow mask was not created");
        var mask = _session.Run(() => env.MaskService.Masks.Single());
        var bitmap = _session.RunAsync(() => env.MaskService.GetBitmapAsync(mask.Id)).GetAwaiter().GetResult();
        Assert.IsTrue(_session.Run(() => bitmap[12, 12, 0]));
        Assert.IsFalse(_session.Run(() => bitmap[1, 1, 0]));

        _session.Run(() => window.Close());
        _session.RunJobs();
    }

    [TestMethod]
    public void Brush_click_edits_active_mask_and_undo_restores_it()
    {
        using var env = new EditingHost();
        var path = env.CreateProject((_, _, _) => (byte)128);
        var app = _session.Run(() =>
        {
            env.CreateAndShowMainWindow();
            return env.App!;
        });
        _session.Run(() => app.OpenProjectAsync(path));
        WaitFor(() => _session.Run(() => app.State.Volume is not null ? new object() : null), "project did not open");

        var mask = _session.RunAsync(() => env.MaskService.CreateAsync("Edit", unchecked((int)0x80FF0000), true)).GetAwaiter().GetResult();
        WaitFor(() => _session.Run(() => app.MaskEditing.ActiveMaskId == mask.Id && app.ToolHost.CanEdit ? new object() : null), "active mask did not load");

        _session.Run(() => app.ToolHost.ActivateTool("layeron.tools.brush"));
        _session.RunJobs();
        _session.Run(() => app.Window.InvalidateVisual());
        _session.RunJobs();
        _session.Run(() => app.Window.CaptureFrame());

        var view = _session.Run(() => FindDescendants<SliceViewControl>(app.Window)
            .Single(candidate => candidate.Orientation == SliceOrientation.Axial));
        var center = _session.Run(() => view.CenterInWindow());
        _session.Run(() => app.Window.SendMouseDown(center, MouseButton.Left));
        _session.Run(() => app.Window.SendMouseUp(center, MouseButton.Left));
        _session.RunJobs();

        WaitFor(() => _session.Run(() => app.MaskEditing.CanUndo ? new object() : null), "brush stroke was not committed");
        var bitmap = _session.RunAsync(() => env.MaskService.GetBitmapAsync(mask.Id)).GetAwaiter().GetResult();
        Assert.IsTrue(_session.Run(() => bitmap.OccupiedBlockCount > 0));

        var undone = _session.RunAsync(() => app.MaskEditing.UndoAsync()).GetAwaiter().GetResult();
        Assert.IsTrue(undone);
        Assert.AreEqual(0, _session.Run(() => bitmap.OccupiedBlockCount));
        _session.RunAsync(() => env.MaskService.FlushSavesAsync()).GetAwaiter().GetResult();
    }

    [TestMethod]
    public void Histogram_highlights_only_bars_inside_the_integer_range()
    {
        var window = _session.Run(() =>
        {
            var control = new RangeHistogramControl
            {
                Width = 420,
                Height = 260,
                MaxValue = 3,
                Histogram = [10, 10, 10, 10],
                PlotBackground = Color.FromRgb(255, 255, 255),
                HistogramBaseColor = Color.FromRgb(120, 120, 120),
                HistogramHighlightColor = Color.FromRgb(255, 0, 0),
                HandleColor = Color.FromRgb(0, 0, 255),
                TextColor = Color.FromRgb(0, 0, 0),
            };
            control.SetRange(1, 2);
            var created = new Window { WindowSize = WindowSize.Fixed(440, 300), Content = control };
            created.Show();
            return (Window: created, Control: control);
        });
        _session.RunJobs();
        var bounds = _session.Run(() => window.Control.Bounds);
        var plotX = bounds.X + 6;
        var plotW = bounds.Width - 12;
        var plotBottom = bounds.Y + bounds.Height - 6;
        var frame = _session.Run(() => window.Window.CaptureFrame());
        var y = (int)(plotBottom - 8);
        var outside0 = _session.Run(() => frame.GetPixel((int)(plotX + plotW * 0.125), y));
        var inside1 = _session.Run(() => frame.GetPixel((int)(plotX + plotW * 0.375), y));
        var inside2 = _session.Run(() => frame.GetPixel((int)(plotX + plotW * 0.625), y));
        var outside3 = _session.Run(() => frame.GetPixel((int)(plotX + plotW * 0.875), y));

        Assert.IsTrue(outside0.R == outside0.G && outside0.G == outside0.B, "outside bar 0 must keep the base color");
        Assert.IsTrue(inside1.R > 200 && inside1.G < 40, "inside bar 1 must be highlighted");
        Assert.IsTrue(inside2.R > 200 && inside2.G < 40, "inside bar 2 must be highlighted");
        Assert.IsTrue(outside3.R == outside3.G && outside3.G == outside3.B, "outside bar 3 must keep the base color");
        _session.Run(() => window.Window.Close());
        _session.RunJobs();
    }

    [TestMethod]
    public void Local_grow_click_commits_grayscale_region_into_active_mask()
    {
        using var env = new EditingHost();
        var path = env.CreateProject((x, y, _) =>
            x is >= 6 and <= 9 && y is >= 6 and <= 9 ? (byte)100 : (byte)0);
        var app = _session.Run(() =>
        {
            env.CreateAndShowMainWindow();
            return env.App!;
        });
        _session.Run(() => app.OpenProjectAsync(path));
        WaitFor(() => _session.Run(() => app.State.Volume is not null ? new object() : null), "project did not open");

        var mask = _session.RunAsync(() => env.MaskService.CreateAsync("Grow", unchecked((int)0x80FF0000), true)).GetAwaiter().GetResult();
        WaitFor(() => _session.Run(() => app.MaskEditing.ActiveMaskId == mask.Id && app.ToolHost.CanEdit ? new object() : null), "active mask did not load");
        _session.Run(() => app.ToolHost.ActivateTool("layeron.tools.magicwand"));
        _session.RunJobs();
        _session.Run(() => app.Window.InvalidateVisual());
        _session.RunJobs();
        _session.Run(() => app.Window.CaptureFrame());

        var view = _session.Run(() => FindDescendants<SliceViewControl>(app.Window)
            .Single(candidate => candidate.Orientation == SliceOrientation.Axial));
        var center = _session.Run(() => view.CenterInWindow());
        _session.Run(() => app.Window.SendMouseDown(center, MouseButton.Left));
        _session.Run(() => app.Window.SendMouseUp(center, MouseButton.Left));
        _session.RunJobs();

        WaitFor(() => _session.Run(() => app.MaskEditing.CanUndo ? new object() : null), "local grow did not commit");
        var bitmap = _session.RunAsync(() => env.MaskService.GetBitmapAsync(mask.Id)).GetAwaiter().GetResult();
        Assert.IsTrue(_session.Run(() => bitmap[7, 7, 0]));
        Assert.IsFalse(_session.Run(() => bitmap[0, 0, 0]));
        _session.RunAsync(() => env.MaskService.FlushSavesAsync()).GetAwaiter().GetResult();
    }

    [TestMethod]
    public void Mask_region_grow_click_creates_new_mask_with_connected_component()
    {
        using var env = new EditingHost();
        var path = env.CreateProject((_, _, _) => (byte)128);
        var app = _session.Run(() =>
        {
            env.CreateAndShowMainWindow();
            return env.App!;
        });
        _session.Run(() => app.OpenProjectAsync(path));
        WaitFor(() => _session.Run(() => app.State.Volume is not null ? new object() : null), "project did not open");

        var source = new Big3DBitMap(16, 16, 4);
        for (var z = 0; z < 4; z++)
        {
            for (var y = 6; y <= 9; y++)
            for (var x = 6; x <= 9; x++)
                source[x, y, z] = true;
            source[1, 1, z] = true;
        }
        var mask = _session.RunAsync(() => env.MaskService.CreateFromBitmapAsync("Source", source, unchecked((int)0x80FF0000)))
            .GetAwaiter().GetResult();
        WaitFor(() => _session.Run(() => app.MaskEditing.ActiveMaskId == mask.Id && app.ToolHost.CanEdit ? new object() : null), "active mask did not load");
        _session.Run(() => app.ToolHost.ActivateTool("layeron.tools.regiongrow"));
        _session.RunJobs();
        _session.Run(() => app.Window.InvalidateVisual());
        _session.RunJobs();
        _session.Run(() => app.Window.CaptureFrame());

        var view = _session.Run(() => FindDescendants<SliceViewControl>(app.Window)
            .Single(candidate => candidate.Orientation == SliceOrientation.Axial));
        var center = _session.Run(() => view.CenterInWindow());
        _session.Run(() => app.Window.SendMouseDown(center, MouseButton.Left));
        _session.Run(() => app.Window.SendMouseUp(center, MouseButton.Left));
        _session.RunJobs();

        var created = WaitFor(() => _session.Run(() => env.MaskService.Masks.Count == 2
            ? env.MaskService.Masks.FirstOrDefault(candidate => candidate.Id != mask.Id)
            : null), "mask region grow did not create a new mask");
        var bitmap = _session.RunAsync(() => env.MaskService.GetBitmapAsync(created.Id)).GetAwaiter().GetResult();
        Assert.IsTrue(_session.Run(() => bitmap[7, 7, 2]));
        Assert.IsFalse(_session.Run(() => bitmap[1, 1, 2]));
        Assert.AreEqual(1, _session.Run(() => env.MaskService.Masks.Single(candidate => candidate.Id == mask.Id).Name == "Source" ? 1 : 0));
    }

    [TestMethod]
    public void Toolbar_tool_buttons_toggle_off_and_window_buttons_open_windows()
    {
        using var env = new EditingHost();
        var path = env.CreateProject((_, _, _) => (byte)128);
        var app = _session.Run(() =>
        {
            env.CreateAndShowMainWindow();
            return env.App!;
        });
        _session.Run(() => app.OpenProjectAsync(path));
        WaitFor(() => _session.Run(() => app.State.Volume is not null ? new object() : null), "project did not open");
        _session.RunJobs();
        _session.Run(() => app.Window.InvalidateVisual());
        _session.RunJobs();
        _session.Run(() => app.Window.CaptureFrame());

        var toolbar = _session.Run(() => FindDescendants<MaskToolBarView>(app.Window).Single());
        var brushPoint = _session.Run(() => toolbar.ToolButtons["layeron.tools.brush"].CenterInWindow());
        _session.Run(() => app.Window.SendClick(brushPoint));
        Assert.AreEqual("layeron.tools.brush", _session.Run(() => app.ToolHost.ActiveToolId));
        _session.Run(() => app.Window.SendClick(brushPoint));
        Assert.IsNull(_session.Run(() => app.ToolHost.ActiveToolId));

        var globalPoint = _session.Run(() => toolbar.ToolButtons["layeron.tools.globalgrow"].CenterInWindow());
        _session.Run(() => app.Window.SendClick(globalPoint));
        WaitFor(() => _session.Run(() => app.GlobalGrowWindow), "global grow button did not open the window");
        _session.Run(() => app.GlobalGrowWindow!.Close());
        _session.RunJobs();

        var thresholdPoint = _session.Run(() => toolbar.ThresholdButton.CenterInWindow());
        _session.Run(() => app.Window.SendClick(thresholdPoint));
        WaitFor(() => _session.Run(() => app.ThresholdWindow), "threshold button did not open the window");
        _session.Run(() => app.ThresholdWindow!.Close());
        _session.RunJobs();
    }

    [TestMethod]
    public void Mask_toolbar_and_threshold_histogram_render_in_headless_frames()
    {
        using var env = new EditingHost();
        var path = env.CreateProject((x, _, _) => (byte)(x * 16));
        var app = _session.Run(() =>
        {
            env.CreateAndShowMainWindow();
            return env.App!;
        });
        _session.Run(() => app.OpenProjectAsync(path));
        WaitFor(() => _session.Run(() => app.State.Volume is not null ? new object() : null), "project did not open");

        _session.RunJobs();
        var toolbar = _session.Run(() => FindDescendants<MaskToolBarView>(app.Window).SingleOrDefault());
        Assert.IsNotNull(toolbar);
        var mainFrame = _session.Run(() => app.Window.CaptureFrame());
        Assert.IsTrue(_session.Run(() => mainFrame.Width > 0 && mainFrame.Height > 0));

        // At the minimum window width, the inline brush options must stay inside the toolbar band.
        _session.Run(() => app.Window.WindowSize = WindowSize.Resizable(900, 600, minWidth: 900, minHeight: 600));
        _session.Run(() => app.ToolHost.ActivateTool("layeron.tools.brush"));
        _session.RunJobs();
        _session.Run(() => app.Window.InvalidateVisual());
        _session.RunJobs();
        _session.Run(() => app.Window.CaptureFrame());
        AssertToolbarFits(app, "brush");
        _session.Run(() => app.ToolHost.ActivateTool("layeron.tools.magicwand"));
        _session.RunJobs();
        _session.Run(() => app.Window.InvalidateVisual());
        _session.RunJobs();
        _session.Run(() => app.Window.CaptureFrame());
        AssertToolbarFits(app, "local grow");

        _session.Run(() => app.OpenThresholdWindow());
        var window = WaitFor(() => _session.Run(() => app.ThresholdWindow), "threshold window did not open");
        var model = _session.Run(() => app.ThresholdModel!);
        WaitFor(() => _session.Run(() => model.Histogram is { Length: > 0 } ? model.Histogram : null), "histogram did not load");
        _session.RunJobs();
        var histogram = _session.Run(() => FindDescendants<RangeHistogramControl>(window).Single());
        Assert.AreEqual(256, _session.Run(() => histogram.Histogram?.Length ?? 0));
        _session.Run(() => histogram.SetRange(32, 160));
        _session.RunJobs();
        var frame = _session.Run(() => window.CaptureFrame());
        Assert.IsTrue(_session.Run(() => frame.Width > 100 && frame.Height > 100));
        _session.Run(() => window.Close());
        _session.RunJobs();
    }

    private static void AssertToolbarFits(MainWindow app, string toolName)
    {
        var overflow = _session.Run(() =>
        {
            var views = new FrameworkElement[]
            {
                FindDescendants<MaskToolBarView>(app.Window).Single(),
                FindDescendants<MaskParametersView>(app.Window).Single(),
            };
            var worst = 0.0;
            var label = "";
            foreach (var view in views)
            {
                var right = 0.0;
                foreach (var element in FindDescendants<FrameworkElement>(view))
                {
                    if (!element.IsVisible || element.Bounds.Width <= 0)
                        continue;
                    var point = element.TranslatePoint(new Point(element.Bounds.Width, 0), view);
                    right = Math.Max(right, point.X);
                }
                var over = right - view.Bounds.Width;
                if (over > worst)
                {
                    worst = over;
                    label = $"{view.GetType().Name}: {right:0.##} > {view.Bounds.Width:0.##}";
                }
            }
            return (Overflow: worst, Label: label);
        });
        Assert.IsTrue(overflow.Overflow <= 1.0, $"{toolName} toolbar content overflowed: {overflow.Label}");
    }

    private static T WaitFor<T>(Func<T?> probe, string failureMessage) where T : class
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < TimeSpan.FromSeconds(20))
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

    private sealed class EditingHost : IDisposable
    {
        private readonly AppLog _log = new();
        private readonly SettingsService _settings;
        private readonly SessionService _sessionService = new();
        private readonly PluginManager _plugins;
        private readonly InputBindingService _inputBindings;
        private readonly SliceViewerState _state;

        public EditingHost()
        {
            RootDirectory = Path.Combine(Path.GetTempPath(), "layeron-edit-headless-" + Guid.NewGuid().ToString("N"));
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

        public string CreateProject(Func<int, int, int, byte> value)
        {
            var path = Path.Combine(RootDirectory, "edit.layeron");
            var volume = new Big3DArray<byte>(16, 16, 4);
            volume.Fill(value);
            var metadata = new VolumeMetadata(
                volume.X, volume.Y, volume.Z, PixelElementType.Byte, new PhysicalSpacing(1, 1, 1), "px");
            SqliteProjectWriter.CreateVolumeProject(path, volume, metadata);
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
            if (App is not null)
                _session.Run(() => App.Window.Close());
            App = null;
            MaskService.Dispose();
            _inputBindings.Dispose();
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
