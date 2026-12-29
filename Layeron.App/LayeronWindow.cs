using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Rendering;

namespace Layeron.App;

/// <summary>
/// VS-style shell window. Where the platform supports extending the client area into the native
/// title bar, the window draws its own title row (menu on the left, title centered across the whole
/// row, chrome buttons on the right) and keeps the OS rounded border/shadow/resize behavior. On
/// platforms without that capability the same row simply becomes a normal menu bar below the
/// native title bar.
/// </summary>
public sealed class LayeronWindow : Window
{
    // Standard Windows caption-bar height at 100% DPI (scales with the window DPI via MewUI DIPs).
    public const double DefaultTitleBarHeight = 32;
    private const double ButtonWidth = 46;
    private const double ChromeGlyphSize = 4.5;

    private readonly Grid _titleBar = new();
    private readonly StackPanel _leftArea = new() { Orientation = Orientation.Horizontal, Spacing = 2 };
    private readonly StackPanel _rightArea = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly StackPanel _controlButtons = new() { Orientation = Orientation.Horizontal };
    private readonly StackPanel _rightGroup = new() { Orientation = Orientation.Horizontal };
    private readonly Button _maximizeButton;
    private readonly TextBlock _titleText;

    // Monochrome Layeron mark from Assets/icon-mono.svg (64 × 64 viewbox). The top slice's
    // observation window is cut out via even-odd filling.
    private static readonly PathGeometry LogoGeometry = CreateLogoGeometry();

    public LayeronWindow(bool useCustomChrome = true)
    {
        UsesCustomChrome = useCustomChrome;
        if (useCustomChrome)
            ExtendClientAreaTitleBarHeight = DefaultTitleBarHeight;
        base.Padding = new Thickness(0);

        StyleSheet = new StyleSheet()
            .With("chrome", CreateChromeButtonStyle)
            .With("close", CreateCloseButtonStyle);

        // One unified chrome color for title row, menu and toolbar so they read as a single VS-like
        // band. Dark keeps the chrome darker than ContainerBackground (the dock panes/toolbar group
        // plates), mirroring how the light theme's chrome sits below its plates; the previous 0.4
        // lerp landed almost exactly on ContainerBackground and erased the toolbar group plates.
        this.WithTheme((theme, window) =>
            window.Background = theme.Palette.WindowBackground.Lerp(
                theme.Palette.ButtonFace,
                theme.IsDark ? 0.15 : 0.65));

        _titleText = new TextBlock
        {
            IsHitTestVisible = false,
            FontWeight = FontWeight.SemiBold,
            FontSize = 13,
            Margin = new Thickness(6, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _titleText.SetBinding(TextBlock.TextProperty, this, TitleProperty);

        var minimize = CreateChromeButton(GlyphKind.WindowMinimize);
        minimize.Click += () => Minimize();
        minimize.SetBinding(UIElement.IsVisibleProperty, this, CanMinimizeProperty);

        var maximizeGlyph = new GlyphElement().Kind(GlyphKind.WindowMaximize).GlyphSize(ChromeGlyphSize);
        _maximizeButton = CreateChromeButton(maximizeGlyph);
        _maximizeButton.Click += () =>
        {
            if (WindowState == WindowState.Maximized)
                Restore();
            else
                Maximize();
        };
        _maximizeButton.SetBinding(UIElement.IsVisibleProperty, this, CanMaximizeProperty);

        var close = CreateChromeButton(GlyphKind.Cross, isClose: true);
        close.Click += () => Close();
        close.SetBinding(UIElement.IsVisibleProperty, this, CanCloseProperty);

        _controlButtons.Add(minimize);
        _controlButtons.Add(_maximizeButton);
        _controlButtons.Add(close);
        _rightGroup.Add(_rightArea);
        _rightGroup.Add(_controlButtons);

        var assetsDirectory = Path.Combine(AppContext.BaseDirectory, "Assets");
        var iconPath = Path.Combine(assetsDirectory, "icon.ico");
        if (File.Exists(iconPath))
            Icon = IconSource.FromFile(iconPath);

        if (useCustomChrome)
        {
            // The in-app mark uses the monochrome icon and inherits the active theme accent.
            var logo = new PathShape
            {
                Data = LogoGeometry,
                Stretch = Stretch.Uniform,
                Width = 20,
                Height = 20,
                Viewbox = new Rect(0, 0, 64, 64),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 4, 0),
                IsHitTestVisible = false,
            };
            logo.WithTheme((theme, shape) => shape.Fill = new SolidColorBrush(theme.Palette.Accent));
            _leftArea.Add(logo);
        }

        _leftArea.HorizontalAlignment = HorizontalAlignment.Left;
        _leftArea.VerticalAlignment = VerticalAlignment.Stretch;
        _rightGroup.HorizontalAlignment = HorizontalAlignment.Right;
        _rightGroup.VerticalAlignment = VerticalAlignment.Stretch;

        _titleBar.MinHeight = DefaultTitleBarHeight;
        _titleBar.Height = DefaultTitleBarHeight;
        // Grid overlays children in one cell, so the title text is centered across the entire row
        // while the menu and window buttons sit on the left/right edges independently.
        _titleBar.Add(_titleText);
        _titleBar.Add(_leftArea);
        _titleBar.Add(_rightGroup);

        _titleBar.MouseDown += e =>
        {
            if (e.Handled)
                return;
            if (e.Button != MouseButton.Left || e.ClickCount != 1)
                return;
            if (e.GetPosition(_titleBar) is Point p &&
                (_leftArea.Bounds.Contains(p) || _rightGroup.Bounds.Contains(p)))
            {
                return;
            }

            DragMove();
            e.Handled = true;
        };
        _titleBar.MouseDoubleClick += e =>
        {
            if (e.Button != MouseButton.Left || !CanMaximize)
                return;
            if (e.GetPosition(_titleBar) is Point p &&
                (_leftArea.Bounds.Contains(p) || _rightGroup.Bounds.Contains(p)))
            {
                return;
            }

            if (WindowState == WindowState.Maximized)
                Restore();
            else
                Maximize();
            e.Handled = true;
        };

        if (useCustomChrome)
        {
            ClientSizeChanged += _ => UpdateChromeState();
            Loaded += () =>
            {
                UpdateChromeState();
                if (BorderBrush.A > 0 &&
                    !ChromeCapabilities.HasFlag(WindowChromeCapabilities.NativeBorderColor) &&
                    !ChromeCapabilities.HasFlag(WindowChromeCapabilities.NativeWindowBorder))
                {
                    BorderThickness = 1;
                }
            };
        }
    }

    /// <summary>
    /// True when the window draws its own title row and, where supported, extends the client area
    /// into the native title bar. False uses the platform's native window chrome on every platform.
    /// </summary>
    public bool UsesCustomChrome { get; }

    /// <summary>Area on the left of the title row, normally holding the main menu bar.</summary>
    public StackPanel TitleBarLeft => _leftArea;

    /// <summary>Area before the window buttons for extra title-bar controls.</summary>
    public StackPanel TitleBarRight => _rightArea;

    /// <summary>Places the application body below the title row inside the window.</summary>
    public void SetBody(UIElement body)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (!UsesCustomChrome)
        {
            Content = body;
            return;
        }

        var root = new DockPanel();
        DockPanel.SetDock(_titleBar, Dock.Top);
        root.Add(_titleBar);
        root.Add(body);
        Content = root;
    }

    private static PathGeometry CreateLogoGeometry()
    {
        var geometry = PathGeometry.Parse(
            "F0 " +
            "M 5 38.05 L 32 51.55 L 59 38.05 L 59 44.85 L 32 58.35 L 5 44.85 Z " +
            "M 5 27.95 L 32 41.45 L 59 27.95 L 59 34.75 L 32 48.25 L 5 34.75 Z " +
            "M 32 5.65 L 59 19.15 L 59 24.65 L 32 38.15 L 5 24.65 L 5 19.15 Z " +
            "M 32 13.15 L 44 19.15 L 32 25.15 L 20 19.15 Z");
        geometry.Freeze();
        return geometry;
    }

    private void UpdateChromeState()
    {
        var hasExtend = ChromeCapabilities.HasFlag(WindowChromeCapabilities.ExtendClientArea);
        ExtendClientAreaTitleBarHeight = hasExtend ? DefaultTitleBarHeight : 0;
        _controlButtons.IsVisible = hasExtend && !HasNativeChromeButtons;
        _rightGroup.Margin = hasExtend ? NativeChromeButtonInset : default;

        var maximized = WindowState == WindowState.Maximized;
        if (_maximizeButton.Content is GlyphElement glyph)
            glyph.Kind = maximized ? GlyphKind.WindowRestore : GlyphKind.WindowMaximize;
    }

    private static Button CreateChromeButton(GlyphKind kind, bool isClose = false) =>
        CreateChromeButton(new GlyphElement().Kind(kind).GlyphSize(ChromeGlyphSize), isClose);

    private static Button CreateChromeButton(Element content, bool isClose = false) => new()
    {
        Content = content,
        MinWidth = ButtonWidth,
        Width = ButtonWidth,
        Height = DefaultTitleBarHeight,
        MinHeight = DefaultTitleBarHeight,
        MaxHeight = DefaultTitleBarHeight,
        StyleName = isClose ? "close" : "chrome",
    };

    private static Style CreateChromeButtonStyle() => new(typeof(Button))
    {
        Transitions = [Transition.Create(Control.BackgroundProperty)],
        Setters =
        [
            Setter.Create(Control.BackgroundProperty, t => t.Palette.ButtonFace.WithAlpha(0)),
            Setter.Create(Control.BorderThicknessProperty, 0.0),
            Setter.Create(Control.CornerRadiusProperty, 0.0),
            Setter.Create(Control.PaddingProperty, new Thickness(0)),
        ],
        Triggers =
        [
            new StateTrigger
            {
                Match = VisualStateFlags.Hot,
                Setters = [Setter.Create(Control.BackgroundProperty, t => t.Palette.ButtonFace)],
            },
            new StateTrigger
            {
                Match = VisualStateFlags.Pressed,
                Setters = [Setter.Create(Control.BackgroundProperty, t => t.Palette.ButtonPressedBackground)],
            },
            new StateTrigger
            {
                Exclude = VisualStateFlags.Enabled,
                Setters = [Setter.Create(Control.BackgroundProperty, t => t.Palette.ButtonFace.WithAlpha(0))],
            },
        ],
    };

    private static Style CreateCloseButtonStyle() => new(typeof(Button))
    {
        Transitions = [Transition.Create(Control.BackgroundProperty)],
        Setters =
        [
            Setter.Create(Control.BackgroundProperty, Color.FromRgb(232, 17, 35).WithAlpha(0)),
            Setter.Create(Control.BorderThicknessProperty, 0.0),
            Setter.Create(Control.CornerRadiusProperty, 0.0),
            Setter.Create(Control.PaddingProperty, new Thickness(0)),
        ],
        Triggers =
        [
            new StateTrigger
            {
                Match = VisualStateFlags.Hot,
                Setters =
                [
                    Setter.Create(Control.BackgroundProperty, Color.FromRgb(232, 17, 35)),
                    Setter.Create(Control.ForegroundProperty, Color.White),
                ],
            },
            new StateTrigger
            {
                Match = VisualStateFlags.Pressed,
                Setters =
                [
                    Setter.Create(Control.BackgroundProperty, Color.FromRgb(200, 12, 28)),
                    Setter.Create(Control.ForegroundProperty, Color.White),
                ],
            },
            new StateTrigger
            {
                Exclude = VisualStateFlags.Enabled,
                Setters = [Setter.Create(Control.BackgroundProperty, Color.FromRgb(232, 17, 35).WithAlpha(0))],
            },
        ],
    };
}
