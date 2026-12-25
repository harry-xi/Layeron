using System.Numerics;
using System.Runtime.Versioning;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Layeron.Mew3D;
using Layeron.Mew3D.Windows;

[assembly: UnsupportedOSPlatform("macos")]

Startup();

// --- Scene: a "mask-derived" sphere plus polyline annotations (cross-slice segments + polygon) ---
var scene = new Scene();
scene.Camera.OrbitTarget = new Vector3(0, 0, 0);
scene.Camera.OrbitDistance = 13f;
scene.Camera.OrbitYaw = 25f;
scene.Camera.OrbitPitch = 22f;
scene.Camera.ApplyOrbit();
scene.Camera.FarPlane = 120f;

scene.Add(MeshPrimitives.CreateGrid(16f, 16, 0.03f, new Vector3(0.20f, 0.26f, 0.36f), "Grid"));
scene.Add(MeshPrimitives.CreateSphere(3.2f, 36, 20, color: null, name: "MaskSurface"),
    new Vector3(0.82f, 0.86f, 0.95f));

// A closed polygon spanning multiple slices (non-planar) drawn as tubes.
Vector3[] polygon =
[
    new(-3.5f, -1.5f, -2.0f),
    new(3.0f, -2.5f, 1.5f),
    new(2.5f, 3.0f, -1.0f),
    new(-2.0f, 2.2f, 2.5f),
];

var annotationBuilder = new MeshBuilder();
for (int i = 0; i < polygon.Length; i++)
{
    AddTube(annotationBuilder, polygon[i], polygon[(i + 1) % polygon.Length], 0.10f, segments: 8);
}
// A cross-slice line segment.
AddTube(annotationBuilder, new Vector3(-4.5f, 2.5f, 4.0f), new Vector3(4.0f, -2.8f, -3.5f), 0.12f, segments: 8);
Mesh annotationMesh = annotationBuilder.Build("Annotations", twoSided: true);
scene.Add(annotationMesh, new Vector3(1.0f, 0.55f, 0.15f));

var view = new Mew3DView
{
    Scene = scene,
    ContinuousAnimation = true,
};

var status = new TextBlock { Text = "Mew3D: pending", FontSize = 12 };
string lastStatus = status.Text;
view.UpdateScene += (_, _) =>
{
    string text = $"Mew3D: {view.PathDescription} | frame {view.LastFrameMilliseconds:0.0} ms | "
                + $"error: {view.LastError ?? "(none)"}";
    if (text != lastStatus)
    {
        lastStatus = text;
        status.Text = text;
    }
};

var hint = new TextBlock
{
    Text = "拖拽旋转 / 滚轮缩放 / Shift+拖拽平移；橙色管状几何体为跨层标注原型",
    FontSize = 12,
};
var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
toolbar.Add(hint);
toolbar.Add(status);

var layout = new DockPanel();
DockPanel.SetDock(toolbar, Dock.Top);
layout.Add(toolbar);
layout.Add(view);

var window = new Window
{
    Title = "Mew3D + MewUI 原型（掩膜网格 + 标注渲染）",
    WindowSize = WindowSize.Resizable(1100, 760, minWidth: 640, minHeight: 420),
    Content = layout,
};

Application.Run(window);

static void AddTube(MeshBuilder builder, Vector3 a, Vector3 b, float radius, int segments)
{
    Vector3 axis = b - a;
    if (axis.LengthSquared() < 1e-8f)
    {
        return;
    }

    axis = Vector3.Normalize(axis);
    Vector3 helper = MathF.Abs(axis.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
    Vector3 u = Vector3.Normalize(Vector3.Cross(axis, helper));
    Vector3 v = Vector3.Cross(axis, u);
    Vector3 white = Vector3.One;

    int baseIndex = builder.VertexCount;
    for (int i = 0; i <= segments; i++)
    {
        float angle = MathF.Tau * i / segments;
        Vector3 radial = MathF.Cos(angle) * u + MathF.Sin(angle) * v;
        builder.AddVertex(a + radial * radius, radial, white);
        builder.AddVertex(b + radial * radius, radial, white);
    }

    for (int i = 0; i < segments; i++)
    {
        int a0 = baseIndex + i * 2;
        int b0 = a0 + 1;
        int a1 = a0 + 2;
        int b1 = a0 + 3;
        builder.AddQuad(a0, a1, b1, b0);
    }
}

static void Startup()
{
    Win32Platform.Register();
    MewVGWin32Backend.Register();
    Windows3DInterop.Register();

    Application.DispatcherUnhandledException += e =>
    {
        Console.Error.WriteLine(e.Exception);
        e.Handled = true;
    };
}
