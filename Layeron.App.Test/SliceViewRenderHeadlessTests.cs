using System.Collections;
using System.Diagnostics;
using System.Reflection;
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
/// Headless regression tests for slice-view rendering and pointer-capture handling:
/// local content updates must not be overwritten by late background refreshes, the display LUT
/// must match the per-pixel reference mapping, and OnMouseUp must never release another element's
/// mouse capture.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class SliceViewRenderHeadlessTests
{
    private static HeadlessSession _session = null!;

    public TestContext TestContext { get; set; } = null!;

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
    public void Display_lut_matches_per_pixel_reference_across_element_types_and_curve_changes()
    {
        using var env = new TestHost();

        var volume8 = new Big3DArray<byte>(16, 16, 4);
        volume8.Fill((x, y, z) =>
        {
            var selector = (x + y * 16 + z * 37) % 11;
            return selector switch
            {
                0 => 0,
                1 => 1,
                2 => 2,
                3 => 63,
                4 => 127,
                5 => 128,
                6 => 129,
                7 => 254,
                8 => 255,
                _ => (byte)(x * 13 + y * 29 + z * 7),
            };
        });
        var metadata8 = new VolumeMetadata(
            volume8.X, volume8.Y, volume8.Z, PixelElementType.Byte, new PhysicalSpacing(1, 1, 1), "px");
        env.SetVolume(volume8, metadata8);
        var view8 = _session.Run(() =>
            new SliceViewControl(env.State, SliceOrientation.Axial, env.InputBindings, log: env.Log));
        AssertLutMatchesReference(view8, env, volume8, 255.0, SliceOrientation.Axial);

        env.SetVolume(volume8, metadata8);
        var volume16 = new Big3DArray<ushort>(16, 16, 4);
        volume16.Fill((x, y, z) =>
        {
            var selector = (x + y * 16 + z * 37) % 11;
            return selector switch
            {
                0 => 0,
                1 => 1,
                2 => 255,
                3 => 256,
                4 => 1024,
                5 => 32767,
                6 => 32768,
                7 => 61440,
                8 => 65534,
                9 => 65535,
                _ => (ushort)(x * 4093 + y * 257 + z * 11),
            };
        });
        var metadata16 = new VolumeMetadata(
            volume16.X, volume16.Y, volume16.Z, PixelElementType.UInt16, new PhysicalSpacing(1, 1, 1), "px");
        env.SetVolume(volume16, metadata16);
        var view16 = _session.Run(() =>
            new SliceViewControl(env.State, SliceOrientation.Axial, env.InputBindings, log: env.Log));
        AssertLutMatchesReference(view16, env, volume16, 65535.0, SliceOrientation.Axial);
    }

    private static void AssertLutMatchesReference(
        SliceViewControl view,
        TestHost env,
        ReadonlyBig3DArray volume,
        double maxValue,
        SliceOrientation orientation)
    {
        var render = typeof(SliceViewControl).GetMethod(
            "RenderBasePixels", BindingFlags.Instance | BindingFlags.NonPublic)!;

        _session.Run(() =>
        {
            var width = env.State.PlaneWidth(orientation);
            var height = env.State.PlaneHeight(orientation);
            var slice = env.State.PlaneSlice(orientation);

            uint[] Render()
            {
                var pixels = new uint[width * height];
                render.Invoke(view, [pixels, volume, slice, width, height]);
                return pixels;
            }

            uint[] Reference(byte[,] plane, DisplayCurve curve, bool useCurve, double max)
            {
                var result = new uint[width * height];
                for (var v = 0; v < height; v++)
                for (var u = 0; u < width; u++)
                {
                    var t = plane[v, u] / max;
                    var mapped = useCurve ? curve.Evaluate(t) : t;
                    var gray = (int)Math.Round(Math.Clamp(mapped, 0.0, 1.0) * 255.0);
                    result[v * width + u] = 0xFF000000u | ((uint)gray << 16) | ((uint)gray << 8) | (uint)gray;
                }
                return result;
            }

            uint[] Reference16(ushort[,] plane, DisplayCurve curve, bool useCurve, double max)
            {
                var result = new uint[width * height];
                for (var v = 0; v < height; v++)
                for (var u = 0; u < width; u++)
                {
                    var t = plane[v, u] / max;
                    var mapped = useCurve ? curve.Evaluate(t) : t;
                    var gray = (int)Math.Round(Math.Clamp(mapped, 0.0, 1.0) * 255.0);
                    result[v * width + u] = 0xFF000000u | ((uint)gray << 16) | ((uint)gray << 8) | (uint)gray;
                }
                return result;
            }

            uint[] Expected()
            {
                var useCurve = env.State.CurveMode;
                var curve = env.State.Curve;
                return volume switch
                {
                    ReadonlyBig3DArray<byte> v8 => Reference(v8.GetXYSlice(slice), curve, useCurve, maxValue),
                    ReadonlyBig3DArray<ushort> v16 => Reference16(v16.GetXYSlice(slice), curve, useCurve, maxValue),
                    _ => throw new AssertFailedException("unexpected volume type"),
                };
            }

            CollectionAssert.AreEqual(Expected(), Render(), "default curve LUT mismatch");
            env.State.SetCurveMode(false);
            CollectionAssert.AreEqual(Expected(), Render(), "linear LUT mismatch");
            env.State.SetCurve(new DisplayCurve(
            [
                new DisplayCurvePoint(0.0, 0.0),
                new DisplayCurvePoint(0.2, 0.5),
                new DisplayCurvePoint(1.0, 1.0),
            ]));
            env.State.SetCurveMode(true);
            CollectionAssert.AreEqual(Expected(), Render(), "custom curve LUT mismatch");
            env.State.SetCurve(new DisplayCurve(
            [
                new DisplayCurvePoint(0.0, 0.1),
                new DisplayCurvePoint(1.0, 0.9),
            ]));
            CollectionAssert.AreEqual(Expected(), Render(), "second custom curve LUT mismatch");
        });
    }

    [TestMethod]
    public void Local_content_update_cancels_pending_refresh_and_late_background_frame_is_discarded()
    {
        using var env = new TestHost();
        var path = env.CreateMaskedProject(grayValue: 128);

        var app = _session.Run(() =>
        {
            env.CreateAndShowMainWindow();
            return env.App!;
        });
        _session.Run(() => app.OpenProjectAsync(path));
        WaitFor(() => _session.Run(() => app.State.Volume is not null ? new object() : null), "project did not open");

        var view = _session.Run(() =>
            FindDescendants<SliceViewControl>(app.Window)
                .Single(candidate => candidate.Orientation == SliceOrientation.Axial));

        _session.Run(() => app.Window.InvalidateVisual());
        _session.RunJobs();
        _session.Run(() => app.Window.CaptureFrame());

        // Wait until the visible mask bitmap has been loaded into the view.
        WaitFor(() => _session.Run(() => MaskCount(view) > 0 ? new object() : null), "mask bitmap did not load into the view");

        _session.Run(() =>
        {
            var state = env.State;
            var slice = state.Z;
            var width = state.PlaneWidth(SliceOrientation.Axial);
            var height = state.PlaneHeight(SliceOrientation.Axial);
            var volume = state.Volume!;

            var maskBitmap = FirstMaskBitmap(view);
            Assert.IsTrue(maskBitmap[2, 2, slice], "mask fixture should start with pixel (2,2) set");

            // Simulate an in-flight background refresh whose CTS is still pending.
            var staleCts = new CancellationTokenSource();
            SetField(view, "_contentRefreshCts", staleCts);
            SetField(view, "_contentRefreshPending", true);
            var staleGeneration = (long)GetField(view, "_contentGeneration")!;

            // A local edit clears a tiny region and applies immediately.
            maskBitmap[2, 2, slice] = false;
            var planeRect = typeof(SliceViewControl).GetNestedType("PlaneRect", BindingFlags.NonPublic)!;
            var rect = Activator.CreateInstance(planeRect, 2, 2, 3, 3)!;
            typeof(SliceViewControl).GetMethod("ApplyLocalContentUpdate", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(view, [rect]);

            Assert.IsTrue(staleCts.IsCancellationRequested, "local update must cancel the pending background refresh");
            var currentGeneration = (long)GetField(view, "_contentGeneration")!;
            Assert.AreNotEqual(staleGeneration, currentGeneration, "local update must advance the content generation");

            var localPixel = ReadTilePixel(view, 2, 2);
            Assert.IsTrue(
                ((localPixel >> 16) & 0xFF) == ((localPixel >> 8) & 0xFF) &&
                ((localPixel >> 8) & 0xFF) == (localPixel & 0xFF),
                $"cleared local pixel should be bare grayscale, got 0x{localPixel:X8}");
            var untouchedPixel = ReadTilePixel(view, 0, 0);
            Assert.IsTrue(
                ((untouchedPixel >> 16) & 0xFF) > ((untouchedPixel >> 8) & 0xFF) + 20,
                $"untouched mask pixel should stay tinted red, got 0x{untouchedPixel:X8}");

            // A late frame from the old scheduled refresh (old generation, even if its token looks live)
            // must be discarded instead of overwriting the fresh local tile.
            var stalePixels = new uint[width * height];
            Array.Fill(stalePixels, 0xFFFF0000u);
            var apply = typeof(SliceViewControl).GetMethod("ApplyContentPixels", BindingFlags.Instance | BindingFlags.NonPublic)!;
            apply.Invoke(view, [stalePixels, CancellationToken.None, volume, slice, width, height, staleGeneration]);
            Assert.AreEqual(localPixel, ReadTilePixel(view, 2, 2), "stale generation frame must not overwrite local content");

            // Even with the current generation, a cancelled token frame must be dropped.
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            apply.Invoke(view, [stalePixels, cancelled.Token, volume, slice, width, height, currentGeneration]);
            Assert.AreEqual(localPixel, ReadTilePixel(view, 2, 2), "cancelled refresh frame must not overwrite local content");

            // Sanity check: a valid current-generation frame is still applied.
            apply.Invoke(view, [stalePixels, CancellationToken.None, volume, slice, width, height, currentGeneration]);
            Assert.AreEqual(0xFFFF0000u, ReadTilePixel(view, 2, 2), "valid refresh frame should apply");
        });

        _session.Run(() => app.Window.Close());
        _session.RunJobs();
    }

    /// <summary>
    /// Regression budget for slice navigation allocations. Before the reusable base/scratch buffers
    /// and zero-allocation Copy*Slice APIs, navigating a 512x512 ushort slice allocated ~1,577,322
    /// bytes per slice (512 KiB GetXYSlice array + 1 MiB base pixel array). The current path allocates
    /// only the status-text strings (~1.3 KiB/slice in this headless setup); WriteAllTiles/GDI tile
    /// locking measured 0 bytes of additional allocation, so no fixed backend cost needs subtracting.
    /// </summary>
    [TestMethod]
    public void Slice_navigation_allocation_budget()
    {
        using var env = new TestHost();
        const int size = 512;
        const int depth = 32;
        const int warmup = 64;
        const int iterations = 32;
        const double budgetBytesPerSlice = 64 * 1024;

        var volume = new Big3DArray<ushort>(size, size, depth);
        volume.Fill((x, y, z) => (ushort)(x * 31 + y * 17 + z * 7));
        var metadata = new VolumeMetadata(
            volume.X, volume.Y, volume.Z, PixelElementType.UInt16, new PhysicalSpacing(1, 1, 1), "px");
        env.SetVolume(volume, metadata);

        var app = _session.Run(() =>
        {
            env.CreateAndShowMainWindow();
            return env.App!;
        });
        _session.Run(() =>
        {
            app.Window.InvalidateVisual();
            app.Window.CaptureFrame();
        });
        _session.RunJobs();

        var totalBytes = _session.Run(() =>
        {
            var state = env.State;
            for (var i = 0; i < warmup; i++)
                state.MoveSlice(SliceOrientation.Axial, (i & 1) == 0 ? 1 : -1);

            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < iterations; i++)
                state.MoveSlice(SliceOrientation.Axial, (i & 1) == 0 ? 1 : -1);
            return GC.GetAllocatedBytesForCurrentThread() - before;
        });

        var perSlice = (double)totalBytes / iterations;
        TestContext.WriteLine($"Slice navigation allocation: total={totalBytes} bytes, per-slice={perSlice:F1} bytes");
        Assert.IsTrue(
            perSlice <= budgetBytesPerSlice,
            $"Slice navigation allocated {perSlice:F1} bytes/slice ({totalBytes} bytes over {iterations} moves), " +
            $"exceeding the {budgetBytesPerSlice:F0} bytes/slice budget.");

        _session.Run(() => app.Window.Close());
        _session.RunJobs();
    }

    [TestMethod]
    public void Mouse_up_does_not_release_capture_owned_by_another_element()
    {
        using var env = new TestHost();
        var state = env.State;

        _session.Run(() =>
        {
            var sliceView = new SliceViewControl(state, SliceOrientation.Axial, env.InputBindings, log: env.Log)
            {
                Height = 100,
            };
            var curveModel = new CurveEditorModel(DisplayCurve.Default);
            var curveEditor = new GrayscaleCurveEditor(curveModel) { Height = 100 };
            var histogram = new RangeHistogramControl { Height = 100 };
            var other = new Border
            {
                Height = 40,
                Background = Color.FromRgb(80, 120, 160),
            };

            var panel = new StackPanel();
            panel.Add(sliceView);
            panel.Add(curveEditor);
            panel.Add(histogram);
            panel.Add(other);
            var window = new Window
            {
                WindowSize = WindowSize.Fixed(480, 420),
                Content = panel,
            };
            window.Show();
            var mouseUp = new MouseEventArgs(
                new Point(20, 20),
                new Point(20, 20),
                MouseButton.Left,
                leftButton: false,
                rightButton: false,
                middleButton: false,
                clickCount: 1,
                ModifierKeys.None);
            var sliceUp = typeof(SliceViewControl).GetMethod(
                "OnMouseUp", BindingFlags.Instance | BindingFlags.NonPublic, null, [typeof(MouseEventArgs)], null)!;
            var curveUp = typeof(GrayscaleCurveEditor).GetMethod(
                "OnMouseUp", BindingFlags.Instance | BindingFlags.NonPublic, null, [typeof(MouseEventArgs)], null)!;
            var histogramUp = typeof(RangeHistogramControl).GetMethod(
                "OnMouseUp", BindingFlags.Instance | BindingFlags.NonPublic, null, [typeof(MouseEventArgs)], null)!;

            // 1) SliceViewControl.OnMouseUp must leave another element's capture untouched.
            Assert.IsTrue(window.CaptureMouse(other, () => { }));
            Assert.IsTrue(other.IsMouseCaptured);
            sliceUp.Invoke(sliceView, [mouseUp]);
            Assert.IsTrue(other.IsMouseCaptured, "SliceViewControl.OnMouseUp released another element's capture");

            // 2) GrayscaleCurveEditor.OnMouseUp while dragging must not release another element's capture.
            Assert.IsTrue(curveModel.BeginDrag(1));
            curveUp.Invoke(curveEditor, [mouseUp]);
            Assert.IsTrue(other.IsMouseCaptured, "GrayscaleCurveEditor.OnMouseUp released another element's capture");
            Assert.IsFalse(curveModel.IsDragging);

            // 3) RangeHistogramControl.OnMouseUp while a handle drag is active must not release another element's capture.
            SetField(histogram, "_dragHandle", 1);
            histogramUp.Invoke(histogram, [mouseUp]);
            Assert.IsTrue(other.IsMouseCaptured, "RangeHistogramControl.OnMouseUp released another element's capture");

            // 4) Each control still releases its own capture on mouse-up.
            Assert.IsTrue(window.CaptureMouse(sliceView, () => { }));
            Assert.IsTrue(sliceView.IsMouseCaptured);
            sliceUp.Invoke(sliceView, [mouseUp]);
            Assert.IsFalse(sliceView.IsMouseCaptured, "SliceViewControl should release its own capture on mouse-up");

            Assert.IsTrue(curveModel.BeginDrag(1));
            Assert.IsTrue(window.CaptureMouse(curveEditor, () => { }));
            Assert.IsTrue(curveEditor.IsMouseCaptured);
            curveUp.Invoke(curveEditor, [mouseUp]);
            Assert.IsFalse(curveEditor.IsMouseCaptured, "GrayscaleCurveEditor should release its own capture on mouse-up");

            SetField(histogram, "_dragHandle", 1);
            Assert.IsTrue(window.CaptureMouse(histogram, () => { }));
            Assert.IsTrue(histogram.IsMouseCaptured);
            histogramUp.Invoke(histogram, [mouseUp]);
            Assert.IsFalse(histogram.IsMouseCaptured, "RangeHistogramControl should release its own capture on mouse-up");

            window.Close();
        });
        _session.RunJobs();
    }

    private static int MaskCount(SliceViewControl view) =>
        ((IDictionary)GetField(view, "_maskBitmaps")!).Count;

    private static Big3DBitMap FirstMaskBitmap(SliceViewControl view)
    {
        var dictionary = (IDictionary)GetField(view, "_maskBitmaps")!;
        foreach (var value in dictionary.Values)
        {
            var bitmap = value!.GetType().GetField("Item2")!.GetValue(value);
            if (bitmap is Big3DBitMap typed)
                return typed;
        }
        throw new AssertFailedException("no loaded mask bitmap in view");
    }

    private static object? GetField(object target, string name) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target);

    private static void SetField(object target, string name, object? value) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    private static uint ReadTilePixel(SliceViewControl view, int x, int y)
    {
        var tiles = (IEnumerable)GetField(view, "_tiles")!;
        foreach (var tile in tiles)
        {
            var type = tile!.GetType();
            var x0 = (int)type.GetProperty("X0")!.GetValue(tile)!;
            var y0 = (int)type.GetProperty("Y0")!.GetValue(tile)!;
            var width = (int)type.GetProperty("Width")!.GetValue(tile)!;
            var height = (int)type.GetProperty("Height")!.GetValue(tile)!;
            if (x < x0 || x >= x0 + width || y < y0 || y >= y0 + height)
                continue;
            var bitmap = (WriteableBitmap)type.GetProperty("Bitmap")!.GetValue(tile)!;
            using var ctx = bitmap.LockForWrite();
            return ctx.PixelsUInt32[(y - y0) * width + (x - x0)];
        }
        throw new AssertFailedException($"no tile covers pixel ({x},{y})");
    }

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

    private sealed class TestHost : IDisposable
    {
        private readonly AppLog _log = new();
        private readonly SettingsService _settings;
        private readonly SessionService _sessionService = new();
        private readonly PluginManager _plugins;
        private readonly InputBindingService _inputBindings;
        private readonly SliceViewerState _state;

        public TestHost()
        {
            RootDirectory = Path.Combine(Path.GetTempPath(), "layeron-render-headless-" + Guid.NewGuid().ToString("N"));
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
        public SliceViewerState State => _state;
        public InputBindingService InputBindings => _inputBindings;
        public AppLog Log => _log;
        public MainWindow? App { get; private set; }

        public void SetVolume(ReadonlyBig3DArray volume, VolumeMetadata metadata) =>
            VolumeService.SetVolume(volume, metadata);

        public string CreateMaskedProject(byte grayValue)
        {
            var path = Path.Combine(RootDirectory, "render.layeron");
            var volume = new Big3DArray<byte>(16, 16, 4);
            volume.Fill((_, _, _) => grayValue);
            var metadata = new VolumeMetadata(
                volume.X, volume.Y, volume.Z, PixelElementType.Byte, new PhysicalSpacing(1, 1, 1), "px");
            SqliteProjectWriter.CreateVolumeProject(path, volume, metadata);

            var bitmap = new Big3DBitMap(16, 16, 4);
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
            if (App is not null)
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
