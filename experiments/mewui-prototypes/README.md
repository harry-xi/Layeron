# MewUI 重构验证原型

三个独立的最小验证工程，暂时放在实验目录，用于确认重构版技术路线可行：

| 工程 | 验证点 |
|---|---|
| `SliceViewPrototype` | MewUI 自绘切片视图：16 位灰度、分段线性映射曲线、物理比例 / 像素等距切换、物理拉伸、屏幕形状不随拉伸变化的笔刷（按屏幕半径落成体素椭圆）、掩膜叠加、十字准线、平移/缩放/翻页 |
| `Model3DPrototype` | Layeron.Mew3D 嵌入 MewUI（MewVG.Win32 后端）：网格场景、管状几何体模拟跨层线段/多边形标注渲染、状态栏输出 GPU 路径与帧耗时 |
| `PluginDockPrototype` | 官方 MewUI.MewDock：模拟插件贡献文档/工具面板、卸载插件关闭其面板、布局保存/恢复（`SaveLayout`/`LoadLayout`）、缺失插件组件的占位回退、插件热更新（快照布局 → 卸载旧内容 → 换新定义 → `LoadLayout` 恢复） |

## 运行

```powershell
cd experiments/mewui-prototypes
dotnet build Layeron.MewUI.Prototypes.slnx

dotnet run --project SliceViewPrototype
dotnet run --project Model3DPrototype
dotnet run --project PluginDockPrototype
dotnet run --project PluginDockPrototype -- --selftest   # 热更新自检

# 或直接运行已构建的 exe：
# PluginDockPrototype.exe --selftest
```

## 热更新验证结论（PluginDockPrototype）

`--selftest` 会执行一次 v1 → v2 的插件热更新并断言以下行为，实测全部通过：

- 先 `SaveLayout()` 快照，再关闭旧插件的面板；
- MewDock 会保留其他插件（标题不同、未重载）的面板**内容实例**（同一个 tab id 复用 host，不重调 `ContentFactory`）；
- 旧插件的面板关闭后 host 被移除，`LoadLayout(snapshot)` 时对该插件调用 `ContentFactory`，用新定义重建内容并恢复到原布局位置；
- **注意**：MewDock `ReleaseContent` 只把内容移出 host，**不会自动 `Dispose`** 内容；宿主必须在卸载插件前自行释放旧内容（否则会钉住插件的加载上下文）；
- 恢复后的布局仍包含新面板的 `component`，可继续保存/恢复。

交互窗口中“热更新统计插件”按钮可反复把统计插件升级到 v2、v3… 观察内容替换。

说明：

- 三个工程目标框架为 `net11.0`，引用 NuGet 版 MewUI / MewDock `0.23.0`，默认后端为 `MewVG.Win32`。
- `Model3DPrototype` 通过相对路径引用 `D:\learn\Layeron.Mew3D` 的源码工程；正式重构时会把 Mew3D 复制进解决方案。
- 切片原型中的映射曲线、掩膜与体积均为程序生成的合成数据，仅用于验证渲染与交互路径。
- 三个程序均已实际启动运行 4 秒无崩溃（2026-12-23）。
