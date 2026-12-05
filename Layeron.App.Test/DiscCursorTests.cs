using System;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Layeron.App.Session;
using Layeron.App.Tools;
using Layeron.App.ViewModels;
using Layeron.App.Views;
using Layeron.Plugin.Abstractions;

namespace Layeron.App.Test;

/// <summary>
/// With the brush or eraser active the viewer must show a ring the size of the stamp instead of the
/// platform crosshair. The ring lives in the viewer (it has to scale with the zoom), so these tests
/// drive a real headless render pass and assert the viewer state that drives it.
/// </summary>
[TestClass]
public sealed class DiscCursorTests
{
    [TestMethod]
    public void BrushAndEraser_RequestADiscCursor_UsingTheirRadiusOption()
    {
        RunOnUiThread(() =>
        {
            var (viewModel, session, window) = ShowViewer();
            var viewer = FindViewer(window);

            session.ToolService.ActivateTool("layeron.tools.brush");
            Dispatcher.UIThread.RunJobs();

            Assert.IsTrue(viewModel.IsDiscCursor, "the brush shows a ring, not a crosshair");
            Assert.IsTrue(viewer.IsDiscCursor, "the viewer is bound to the disc mode");
            Assert.AreEqual(3d, viewModel.DiscCursorRadius, "the ring follows the radius option");
            Assert.AreEqual(3d, viewer.DiscCursorRadius, "the viewer picks up the radius");

            session.ToolService.SetNumber("layeron.tools.brush", "radius", 21);
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(21d, viewModel.DiscCursorRadius, "a radius change resizes the ring live");
            Assert.AreEqual(21d, viewer.DiscCursorRadius, "the viewer follows the radius change");

            session.ToolService.ActivateTool("layeron.tools.eraser");
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(viewModel.IsDiscCursor, "the eraser shows a ring too");
            Assert.AreEqual(3d, viewModel.DiscCursorRadius, "the eraser keeps its own radius default");
            window.Close();
        });
    }

    [TestMethod]
    public void RegionTools_KeepThePlainCrosshair()
    {
        RunOnUiThread(() =>
        {
            var (viewModel, session, window) = ShowViewer();

            session.ToolService.ActivateTool("layeron.tools.rectangle");
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(viewModel.IsDiscCursor, "region tools keep the crosshair");

            session.ToolService.ActivateTool(null);
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(viewModel.IsDiscCursor, "browse mode has no ring");

            window.Close();
        });
    }

    private static (SliceViewerViewModel ViewModel, ISession Session, Window Window) ShowViewer()
    {
        var sessions = new SessionManager();
        var session = sessions.CreateSession();
        var viewModel = new SliceViewerViewModel(SliceAxis.Axial, sessions);
        var view = new SliceViewerView { DataContext = viewModel };
        var window = new Window { Width = 400, Height = 400, Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (viewModel, session, window);
    }

    private static CustomImageViewer FindViewer(Window window) =>
        window.GetVisualDescendants().OfType<CustomImageViewer>().First();

    private static void RunOnUiThread(Action action)    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessApp));
        session.Dispatch(action, CancellationToken.None).GetAwaiter().GetResult();
    }

    public sealed class HeadlessApp : Application
    {
        public override void Initialize()
        {
            Styles.Add(new Avalonia.Themes.Simple.SimpleTheme());
        }
    }
}
