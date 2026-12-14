using System;
using System.Diagnostics;
using System.Threading;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Avalonia.Threading;
using Layeron.App.Models;
using Layeron.App.Session;
using Layeron.App.Tools;
using Layeron.App.ViewModels;
using Layeron.Big3DArray;
using Layeron.Plugin.Abstractions;

namespace Layeron.App.Test;

/// <summary>
/// The mask tools panel and the slice tool that picks its region-grow seed. Both are exercised
/// through the host classes the application uses (<see cref="SliceToolService"/>,
/// <see cref="MaskManagerViewModel"/>), not through stubs, so the tests cover the wiring as well.
/// </summary>
[TestClass]
public sealed class MaskToolsPanelTests
{
    private const string GrowToolId = "layeron.tools.regiongrow";

    [TestMethod]
    public void RegionGrowTool_IsABuiltInAndPicksTheSeedUnderTheClick()
    {
        RunOnUiThread(() =>
        {
            var sessions = new SessionManager();
            var session = sessions.CreateSession();
            var layer = AddMask(session, 24, 24, 24, (x, y, z) => (x, y, z) == (5, 6, 7));
            var service = session.ToolService;

            Assert.IsNotNull(new ToolCatalog().Find(GrowToolId), "the region grow tool must be built in");
            service.ActivateTool(GrowToolId);

            // XY: U = X, V = Y, slice index = Z.
            Press(service, SlicePlane.XY, index: 7, u: 5, v: 6);

            Assert.IsNotNull(service.Seed);
            var seed = service.Seed!.Value;
            Assert.AreEqual((5, 6, 7), (seed.X, seed.Y, seed.Z));
            Assert.AreSame(layer, seed.Layer);
        });
    }

    [TestMethod]
    public void RegionGrowTool_IgnoringEmptyVoxelsAndEscapingTheSeed()
    {
        RunOnUiThread(() =>
        {
            var sessions = new SessionManager();
            var session = sessions.CreateSession();
            AddMask(session, 24, 24, 24, (x, y, z) => (x, y, z) == (5, 6, 7));
            var service = session.ToolService;
            service.ActivateTool(GrowToolId);

            Press(service, SlicePlane.XY, index: 7, u: 9, v: 9);
            Assert.IsNull(service.Seed, "a click on an unset voxel must not become a seed");

            Press(service, SlicePlane.XY, index: 7, u: 5, v: 6);
            Assert.IsNotNull(service.Seed);

            service.HandleKey(SliceToolKey.Escape);
            Assert.IsNull(service.Seed, "Escape clears the seed");
        });
    }

    [TestMethod]
    public void Panel_BooleanUnionAddsANewLayerAndLeavesTheInputsAlone()
    {
        RunOnUiThread(() =>
        {
            var sessions = new SessionManager();
            var session = sessions.CreateSession();
            var left = AddMask(session, 20, 20, 4, (x, _, _) => x < 10);
            var right = AddMask(session, 20, 20, 4, (x, _, _) => x >= 5);

            using var panel = new MaskToolsViewModel(sessions);
            panel.SelectedLeft = left;
            panel.SelectedRight = right;
            panel.SelectedOperation = panel.Operations[0];

            Execute(panel.BooleanCommand);
            WaitUntil(() => session.MaskManager.Masks.Count == 3, panel.StatusText);

            var result = session.MaskManager.Masks[^1];
            for (var x = 0; x < 20; x++)
                Assert.IsTrue(result.Bitmap![x, 0, 0], $"union must contain x={x}");

            for (var x = 0; x < 10; x++)
                Assert.IsTrue(left.Bitmap![x, 0, 0], "the left input must not be modified");
            for (var x = 10; x < 20; x++)
                Assert.IsFalse(left.Bitmap![x, 0, 0]);
            for (var x = 0; x < 5; x++)
                Assert.IsFalse(right.Bitmap![x, 0, 0]);
        });
    }

    [TestMethod]
    public void Panel_ClipPublishesTheBoxContents()
    {
        RunOnUiThread(() =>
        {
            var sessions = new SessionManager();
            var session = sessions.CreateSession();
            var source = AddMask(session, 20, 20, 20, (_, _, _) => true);

            using var panel = new MaskToolsViewModel(sessions);
            panel.SelectedClip = source;
            panel.BoxMinX = 4;
            panel.BoxMaxX = 6;
            panel.BoxMinY = 5;
            panel.BoxMaxY = 8;
            panel.BoxMinZ = 2;
            panel.BoxMaxZ = 3;

            Execute(panel.ClipCommand);
            WaitUntil(() => session.MaskManager.Masks.Count == 2, panel.StatusText);

            var result = session.MaskManager.Masks[^1];
            Assert.AreEqual(3 * 4 * 2L, CountSet(result.Bitmap!));
            Assert.IsTrue(result.Bitmap![4, 5, 2]);
            Assert.IsFalse(result.Bitmap![3, 5, 2]);
            Assert.IsFalse(result.Bitmap![4, 9, 2]);
            Assert.IsFalse(result.Bitmap![4, 5, 4]);
        });
    }

    [TestMethod]
    public void Panel_GrowPublishesTheSeedComponent()
    {
        RunOnUiThread(() =>
        {
            var sessions = new SessionManager();
            var session = sessions.CreateSession();
            var source = AddMask(session, 16, 16, 16, (x, y, z) => x < 4 && y < 4 && z < 4);
            source.Bitmap![10, 10, 10] = true;

            using var panel = new MaskToolsViewModel(sessions);
            panel.SelectedGrow = source;
            panel.SeedX = 1;
            panel.SeedY = 1;
            panel.SeedZ = 1;
            panel.SelectedConnectivity = 0;

            Execute(panel.GrowCommand);
            WaitUntil(() => session.MaskManager.Masks.Count == 2, panel.StatusText);

            var result = session.MaskManager.Masks[^1];
            Assert.AreEqual(64L, CountSet(result.Bitmap!), "only the 4x4x4 component belongs to the seed");
            Assert.IsTrue(result.Bitmap![3, 3, 3]);
            Assert.IsFalse(result.Bitmap![10, 10, 10]);
        });
    }

    [TestMethod]
    public void Panel_FollowsTheSeedPickedOnASlice()
    {
        RunOnUiThread(() =>
        {
            var sessions = new SessionManager();
            var session = sessions.CreateSession();
            var layer = AddMask(session, 24, 24, 24, (x, y, z) => (x, y, z) == (2, 3, 4));

            using var panel = new MaskToolsViewModel(sessions);
            Assert.IsFalse(panel.HasSeed);

            session.ToolService.ActivateTool(GrowToolId);
            Press(session.ToolService, SlicePlane.XZ, index: 3, u: 2, v: 4);

            Assert.IsTrue(panel.HasSeed);
            Assert.AreEqual(MaskToolsViewModel.GrowSection, panel.SelectedSection,
                "picking a seed must switch to the section with the grow button");
            Assert.AreEqual(2.0, panel.SeedX);
            Assert.AreEqual(3.0, panel.SeedY);
            Assert.AreEqual(4.0, panel.SeedZ);
            Assert.AreSame(layer, panel.SelectedGrow);
            StringAssert.Contains(panel.SeedText, "(2, 3, 4)");
        });
    }

    [TestMethod]
    public void Panel_ViewLoadsAndBindsAgainstALiveSession()
    {
        RunOnUiThread(() =>
        {
            var sessions = new SessionManager();
            var session = sessions.CreateSession();
            AddMask(session, 16, 16, 16, (x, _, _) => x < 8);

            using var panel = new MaskToolsViewModel(sessions);
            var view = new Layeron.App.Views.MaskToolsView { DataContext = panel };
            view.Measure(new Avalonia.Size(320, 760));

            Assert.AreEqual(1, panel.Layers.Count);
            Assert.AreEqual(15.0, panel.MaxX);
            Assert.IsTrue(panel.SeedText.Length > 0);
        });
    }

    [TestMethod]
    public void Panel_SectionRailIsNarrowAndUsesVerticalChineseLabels()
    {
        RunOnUiThread(() =>
        {
            var sessions = new SessionManager();
            var session = sessions.CreateSession();
            AddMask(session, 16, 16, 16, (x, _, _) => x < 8);

            using var panel = new MaskToolsViewModel(sessions);
            var view = new Layeron.App.Views.MaskToolsView { DataContext = panel };
            var window = new Window { Width = 320, Height = 760, Content = view };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var rail = view.GetVisualDescendants().OfType<RadioButton>()
                .Where(button => button.Classes.Contains("rail"))
                .ToList();

            Assert.AreEqual(3, rail.Count, "the rail has one entry per operation");
            foreach (var button in rail)
            {
                Assert.IsTrue(button.Bounds.Width <= 20,
                    $"the rail must stay one thin column, got {button.Bounds.Width:0.#}");
                Assert.IsTrue(button.Bounds.Height > button.Bounds.Width,
                    $"labels are vertical, got {button.Bounds.Width:0.#}x{button.Bounds.Height:0.#}");

                // Vertical Chinese typesetting keeps the glyphs upright and stacks them; a rotated
                // TextBlock would tip the characters over, which is what this asserts against.
                var label = button.Content as TextBlock;
                Assert.IsNotNull(label, "each rail entry carries its own label");
                Assert.IsTrue(label!.Text?.Contains('\n') == true, "the label stacks its characters");
                Assert.IsNull(label.RenderTransform, "vertical text must not be a rotation");
            }

            // The selected section must be readable at a glance: a filled background on the rail
            // entry, not just the accent bar.
            var frames = rail
                .Select(button => button.GetVisualDescendants()
                    .OfType<Border>()
                    .FirstOrDefault(border => border.Name == "PART_Frame"))
                .ToList();
            Assert.IsNotNull(frames[0], "the rail entry template exposes its frame");
            Assert.IsTrue(Alpha(frames[0]!.Background) > 0, "the selected entry is filled");
            Assert.AreEqual(0, Alpha(frames[1]!.Background), "an unselected entry is transparent");

            Execute(panel.ShowClipCommand);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.IsTrue(panel.IsClipSelected, "the rail switches the visible section");
            Assert.IsTrue(rail[1].IsChecked == true, "the rail reflects the selection");
            Assert.IsTrue(Alpha(frames[1]!.Background) > 0, "the fill follows the selection");
            Assert.AreEqual(0, Alpha(frames[0]!.Background), "the previous entry loses its fill");

            var visibleTitles = view.GetVisualDescendants().OfType<TextBlock>()
                .Where(block => block.Classes.Contains("sectionTitle") && block.IsEffectivelyVisible)
                .Select(block => block.Text)
                .ToList();
            Assert.AreEqual(1, visibleTitles.Count, "exactly one section is visible at a time");
            Assert.AreEqual("立方体裁剪", visibleTitles[0]);

            window.Close();
        });
    }

    private static byte Alpha(IBrush? brush) => brush is ISolidColorBrush solid ? solid.Color.A : (byte)0;

    private static MaskLayer AddMask(
        ISession session, int sizeX, int sizeY, int sizeZ, Func<int, int, int, bool> set)
    {
        session.SharedData.Array = Volume(sizeX, sizeY, sizeZ);
        var bitmap = new Big3DBitMap(sizeX, sizeY, sizeZ);
        for (var z = 0; z < sizeZ; z++)
        for (var y = 0; y < sizeY; y++)
        for (var x = 0; x < sizeX; x++)
            if (set(x, y, z))
                bitmap[x, y, z] = true;

        var layer = new MaskLayer
        {
            Name = $"mask {session.MaskManager.Masks.Count + 1}",
            Bitmap = bitmap
        };

        session.MaskManager.AddLayer(layer);
        session.MaskManager.RaiseMasksContentChanged();
        return layer;
    }

    private static Big3DArray<byte> Volume(int sizeX, int sizeY, int sizeZ)
    {
        var volume = new Big3DArray<byte>(sizeX, sizeY, sizeZ);
        for (var z = 0; z < sizeZ; z++)
        for (var y = 0; y < sizeY; y++)
        for (var x = 0; x < sizeX; x++)
            volume[x, y, z] = 100;

        return volume;
    }

    private static void Press(SliceToolService service, SlicePlane plane, int index, double u, double v) =>
        service.HandlePointer(plane, index, u, v, SlicePointerPhase.Press, SliceKeyModifiers.None, 1);

    private static void Execute(ICommand command) => command.Execute(null);

    /// <summary>
    /// Pumps the dispatcher until the condition holds. Panel operations return through
    /// <c>Dispatcher.UIThread.Post</c>, so the test has to let the loop run instead of awaiting.
    /// </summary>
    private static void WaitUntil(Func<bool> condition, string status)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition())
        {
            if (deadline.Elapsed > TimeSpan.FromSeconds(20))
                Assert.Fail($"condition not reached; panel status: {status}");

            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }

        Dispatcher.UIThread.RunJobs();
    }

    private static long CountSet(Big3DBitMap map)
    {
        long count = 0;
        for (var z = 0; z < map.SizeZ; z++)
        for (var y = 0; y < map.SizeY; y++)
        for (var x = 0; x < map.SizeX; x++)
            if (map[x, y, z])
                count++;

        return count;
    }

    private static void RunOnUiThread(Action action)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessApp));
        session.Dispatch(action, CancellationToken.None).GetAwaiter().GetResult();
    }

    public sealed class HeadlessApp : Application
    {
        public override void Initialize()
        {
            RequestedThemeVariant = ThemeVariant.Dark;
            Styles.Add(new Avalonia.Themes.Simple.SimpleTheme());

            // The panel's rail uses the application palette (accent tint, foreground levels), so
            // the headless host has to provide it - otherwise the resource lookups silently fall
            // back to nothing and a colour assertion would be meaningless.
            Resources.MergedDictionaries.Add(new Avalonia.Markup.Xaml.Styling.ResourceInclude(
                new Uri("avares://Layeron.App/"))
            {
                Source = new Uri("avares://Layeron.App/Styles/LayeronPalette.Dark.axaml")
            });
        }
    }
}
