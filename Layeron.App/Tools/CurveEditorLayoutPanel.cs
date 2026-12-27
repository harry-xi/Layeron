using Aprillz.MewUI;
using Aprillz.MewUI.Controls;

namespace Layeron.App.Tools;

/// <summary>
/// Lays out the curve editor's control row and plot with one uniform gap on every edge and between
/// both groups. When the available area is very wide and short (height / width below 1:4), the three
/// controls are stacked vertically on the left and the plot takes the remaining width on the right.
/// </summary>
internal sealed class CurveEditorLayoutPanel : Panel
{
    public const double Gap = 6.0;
    public const double StackAspectThreshold = 0.25;

    private readonly Grid _controls;
    private readonly UIElement _editor;
    private bool _configured;
    private bool _stacked;

    public CurveEditorLayoutPanel(Grid controls, UIElement editor)
    {
        _controls = controls ?? throw new ArgumentNullException(nameof(controls));
        _editor = editor ?? throw new ArgumentNullException(nameof(editor));
        Add(_controls);
        Add(_editor);
    }

    /// <summary>Whether the controls are currently stacked on the left side.</summary>
    public bool AreControlsStacked => _stacked;

    protected override Size MeasureContent(Size availableSize)
    {
        var stacked = ShouldStack(availableSize);
        ConfigureControls(stacked);
        var (controlsSize, editorSize) = MeasureChildren(availableSize, stacked);

        var contentWidth = stacked
            ? controlsSize.Width + Gap + editorSize.Width
            : Math.Max(controlsSize.Width, editorSize.Width);
        var contentHeight = stacked
            ? Math.Max(controlsSize.Height, editorSize.Height)
            : controlsSize.Height + Gap + editorSize.Height;

        var width = contentWidth + Gap * 2;
        var height = contentHeight + Gap * 2;
        if (double.IsFinite(availableSize.Width))
            width = Math.Min(width, Math.Max(0, availableSize.Width));
        if (double.IsFinite(availableSize.Height))
            height = Math.Min(height, Math.Max(0, availableSize.Height));
        return new Size(Math.Max(0, width), Math.Max(0, height));
    }

    protected override void ArrangeContent(Rect bounds)
    {
        var stacked = ShouldStack(bounds.Size);
        if (!_configured || stacked != _stacked)
        {
            ConfigureControls(stacked);
            MeasureChildren(bounds.Size, stacked);
        }

        var inner = bounds.Deflate(new Thickness(Gap));
        if (inner.Width < 0 || inner.Height < 0)
            inner = new Rect(inner.X, inner.Y, Math.Max(0, inner.Width), Math.Max(0, inner.Height));

        if (stacked)
        {
            var controlsWidth = Math.Min(_controls.DesiredSize.Width, inner.Width);
            var controlsHeight = Math.Min(_controls.DesiredSize.Height, inner.Height);
            _controls.Arrange(new Rect(inner.X, inner.Y, controlsWidth, controlsHeight));

            var editorX = inner.X + controlsWidth + Gap;
            var editorWidth = Math.Max(0, inner.Right - editorX);
            var editorHeight = Math.Min(_editor.DesiredSize.Height, inner.Height);
            _editor.Arrange(new Rect(editorX, inner.Y, editorWidth, editorHeight));
        }
        else
        {
            var controlsHeight = Math.Min(_controls.DesiredSize.Height, inner.Height);
            _controls.Arrange(new Rect(inner.X, inner.Y, inner.Width, controlsHeight));

            var editorY = inner.Y + controlsHeight + Gap;
            var editorHeight = Math.Min(_editor.DesiredSize.Height, Math.Max(0, inner.Bottom - editorY));
            _editor.Arrange(new Rect(inner.X, editorY, inner.Width, editorHeight));
        }
    }

    private (Size Controls, Size Editor) MeasureChildren(Size availableSize, bool stacked)
    {
        var finiteWidth = double.IsFinite(availableSize.Width);
        var finiteHeight = double.IsFinite(availableSize.Height);
        var innerWidth = finiteWidth ? Math.Max(0, availableSize.Width - Gap * 2) : double.PositiveInfinity;
        var innerHeight = finiteHeight ? Math.Max(0, availableSize.Height - Gap * 2) : double.PositiveInfinity;

        if (stacked)
        {
            _controls.Measure(new Size(double.PositiveInfinity, innerHeight));
            var controlsSize = _controls.DesiredSize;
            var editorWidth = finiteWidth ? Math.Max(0, innerWidth - controlsSize.Width - Gap) : double.PositiveInfinity;
            _editor.Measure(new Size(editorWidth, innerHeight));
            return (controlsSize, _editor.DesiredSize);
        }
        else
        {
            _controls.Measure(new Size(innerWidth, double.PositiveInfinity));
            var controlsSize = _controls.DesiredSize;
            var editorHeight = finiteHeight
                ? Math.Max(0, innerHeight - controlsSize.Height - Gap)
                : double.PositiveInfinity;
            _editor.Measure(new Size(innerWidth, editorHeight));
            return (controlsSize, _editor.DesiredSize);
        }
    }

    private static bool ShouldStack(Size size) =>
        double.IsFinite(size.Width) &&
        double.IsFinite(size.Height) &&
        size.Width > 0 &&
        size.Height > 0 &&
        size.Height / size.Width < StackAspectThreshold;

    private void ConfigureControls(bool stacked)
    {
        if (_configured && _stacked == stacked)
            return;

        _configured = true;
        _stacked = stacked;
        _controls.Spacing = Gap;
        _controls.ColumnDefinitions.Clear();
        _controls.RowDefinitions.Clear();

        var buttons = _controls.Children;
        if (stacked)
        {
            _controls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            for (var i = 0; i < buttons.Count; i++)
            {
                _controls.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Grid.SetColumn(buttons[i], 0);
                Grid.SetRow(buttons[i], i);
            }
        }
        else
        {
            for (var i = 0; i < buttons.Count; i++)
            {
                _controls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Star });
                Grid.SetColumn(buttons[i], i);
                Grid.SetRow(buttons[i], 0);
            }

            _controls.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }
    }
}
