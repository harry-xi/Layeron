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

namespace Layeron.App.Test;

/// <summary>
/// The toolbox renders each numeric tool option as a <see cref="NumericUpDown"/> whose Value is
/// two-way bound to the session's option value. Writing an option raises StateChanged, so the panel
/// must not recreate the option editors on that signal: doing so destroys the control the user is
/// typing into after the first digit, which reads as "the box loses focus after one character".
/// </summary>
[TestClass]
public sealed class ToolboxNumericInputTests
{
    [TestMethod]
    public void TypingSeveralDigits_KeepsFocusAndReachesTheOption()
    {
        RunOnUiThread(() =>
        {
            var (view, session, window) = ShowToolbox();

            session.ToolService.ActivateTool("layeron.tools.brush");
            Dispatcher.UIThread.RunJobs();
            Dispatcher.UIThread.RunJobs();

            // Above the option editors sits the auto-connect gap box; the brush then declares
            // Radius (default 3) and Depth (default 0).
            var boxes = view.GetVisualDescendants().OfType<NumericUpDown>().ToList();
            Assert.AreEqual(3, boxes.Count, "gap box plus radius and depth");
            var radius = boxes[1];
            Assert.AreEqual(3m, radius.Value, "radius default");

            var textBox = radius.GetVisualDescendants().OfType<TextBox>().Single();
            textBox.Focus();
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(textBox.IsFocused, "the inner text box takes focus");

            textBox.SelectAll();
            window.KeyTextInput("1");
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(textBox.IsFocused, "focus must survive the first typed digit");
            window.KeyTextInput("2");
            Dispatcher.UIThread.RunJobs();

            Assert.IsTrue(textBox.IsFocused, "focus survives the second digit too");
            Assert.AreEqual(12d, session.ToolService.GetNumber("layeron.tools.brush", "radius"),
                "both digits reach the option");

            window.Close();
        });
    }

    [TestMethod]
    public void TypingSeveralDigits_IntoTheAutoConnectGap_KeepsFocus()
    {
        RunOnUiThread(() =>
        {
            var (view, session, window) = ShowToolbox();

            var gap = view.GetVisualDescendants().OfType<NumericUpDown>().First();
            Assert.AreEqual(16m, gap.Value, "default gap");

            var textBox = gap.GetVisualDescendants().OfType<TextBox>().Single();
            textBox.Focus();
            Dispatcher.UIThread.RunJobs();

            textBox.SelectAll();
            foreach (var digit in "100")
            {
                window.KeyTextInput(digit.ToString());
                Dispatcher.UIThread.RunJobs();
            }

            Assert.IsTrue(textBox.IsFocused, "focus survives every digit");
            Assert.AreEqual(100, session.ToolService.AutoConnectMaxGap, "the whole number reaches the service");

            window.Close();
        });
    }

    [TestMethod]
    public void SwitchingTools_ReplacesTheOptionEditors()
    {
        RunOnUiThread(() =>
        {
            var (view, session, window) = ShowToolbox();

            session.ToolService.ActivateTool("layeron.tools.brush");
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(3, view.GetVisualDescendants().OfType<NumericUpDown>().Count(),
                "gap plus the brush's two options");

            session.ToolService.ActivateTool("layeron.tools.magicwand");
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            // The magic wand declares tolerance and window, so the old editors give way to its own.
            // Detached ItemsControl containers may linger for a layout pass, so assert what is shown.
            var visible = view.GetVisualDescendants().OfType<NumericUpDown>()
                .Where(control => control.IsEffectivelyVisible)
                .ToList();
            Assert.AreEqual(3, visible.Count, "gap plus tolerance and window");

            window.Close();
        });
    }

    private static (ToolboxView View, ISession Session, Window Window) ShowToolbox()
    {
        var sessions = new SessionManager();
        var catalog = new ToolCatalog();
        var session = sessions.CreateSession(catalog);
        var viewModel = new ToolboxViewModel(sessions, catalog);
        var view = new ToolboxView { DataContext = viewModel };
        var window = new Window { Width = 320, Height = 800, Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (view, session, window);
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
            Styles.Add(new Avalonia.Themes.Simple.SimpleTheme());
        }
    }
}
