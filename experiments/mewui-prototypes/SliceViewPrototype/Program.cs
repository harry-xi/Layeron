using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Layeron.Prototypes.SliceView;

Startup();

// Synthetic 16-bit volume with anisotropic physical spacing (mm).
var volume = new SyntheticVolume(width: 256, height: 256, depth: 120);
var spacing = new VoxelSpacing(X: 0.60, Y: 0.90, Z: 2.50);
var view = new SliceViewControl(volume, spacing);

var info = new TextBlock { Text = view.Describe(), FontSize = 12 };
view.InfoChanged += text => info.Text = text;

var physicalCheck = new CheckBox().Content("物理比例 (关闭=像素等距)").IsChecked(true);
physicalCheck.CheckedChanged += value => view.PhysicalMode = value == true;

var curveCheck = new CheckBox().Content("映射曲线 (关闭=线性)").IsChecked(true);
curveCheck.CheckedChanged += value => view.CurveMode = value == true;

var resetButton = new Button().Content("重置视图");
resetButton.Click += () => view.ResetView();

var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
toolbar.Add(physicalCheck);
toolbar.Add(curveCheck);
toolbar.Add(resetButton);
toolbar.Add(info);

var layout = new DockPanel();
DockPanel.SetDock(toolbar, Dock.Top);
layout.Add(toolbar);
layout.Add(view);

var window = new Window
{
    Title = "MewUI 切片视图原型（16 位 + 映射曲线 + 物理拉伸 + 掩膜）",
    WindowSize = WindowSize.Resizable(1100, 780, minWidth: 640, minHeight: 420),
    Content = layout,
};

Application.Run(window);

static void Startup()
{
    Win32Platform.Register();
    MewVGWin32Backend.Register();

    Application.DispatcherUnhandledException += e =>
    {
        Console.Error.WriteLine(e.Exception);
        e.Handled = true;
    };
}
