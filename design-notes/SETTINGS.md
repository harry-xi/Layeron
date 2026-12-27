# 设置与插件设置页面

> 状态：已实现最小垂直切片（JSON 用户设置、设置窗口、属性自动生成页、插件设置页扩展点）。

## 1. 分层

| 位置 | 职责 |
|---|---|
| `Layeron.Contracts/Settings` | `ISettingsService` / `ISettingsSection<T>`、`SettingsPageDescriptor`、`[SettingsPage]` / `[Setting]` / `[SettingSwatch]`、`SettingsSchema` 反射描述器。不引用 MewUI。 |
| `Layeron.Contracts.UI/Settings` | `SettingsPageContribution`（自定义 `ContentFactory` 或自动生成 `Generated`）、`SettingsPageRegistration<T>`、`IPluginContext` 扩展方法。 |
| `Layeron.Core` | `JsonSettingsStore`（JSON DOM、去抖原子保存、损坏备份）、`SettingsService`（强类型 section、共享句柄、变更通知）。 |
| `Layeron.App/Settings` | `SettingsWindow`（单实例窗口）、`SettingsPageCatalog`（内置 + 扩展点页面）、`GeneratedSettingsPageView`（MewUI 控件渲染）、`SettingsPageContentHost`（内容生命周期）、`AppearanceSettings` / `AppearanceApplier`。 |
| `Layeron.Plugin` | 不改动；使用现有 `ExtensionPoint<T>` 与上下文自动撤销。 |

## 2. JSON 存储

位置：`%AppData%\Layeron\settings.json`，可用环境变量 `LAYERON_SETTINGS_PATH` 覆盖（测试/调试）。

```json
{
  "version": 1,
  "sections": {
    "app.appearance": { "mode": "Dark", "accent": "Purple" },
    "plugin.my.plugin.options": { "count": 5 }
  }
}
```

- section 键：宿主 `app.*`，插件 `plugin.<pluginId>.*`（`AddSettingsPage` 自动加前缀）。
- 只保存与类默认值不同的属性；缺失字段使用默认值，重置即删除覆盖值。
- 保留未知 section 与 section 内未知属性；未知属性在已知属性写回时不会被删除。
- 属性名 camelCase，枚举写成字符串；读取允许注释与尾随逗号。
- 保存延迟 300ms 合并，同目录临时文件后原子替换；退出时 flush。
- 损坏 JSON 会重命名为 `settings.json.corrupt-<timestamp>-<suffix>.json` 并回退默认值。
- 非法单字段值记录 warning 并保留其余合法字段。
- section 句柄释放后立即释放强类型实例与反射缓存，JSON 保留。

## 3. 插件注册

### 自动生成页

```csharp
[SettingsPage("options", Title = "示例插件", Category = "插件", Order = 300)]
public sealed class ExampleSettings
{
    [Setting(Title = "启用缓存", Order = 0)]
    public bool EnableCache { get; set; } = true;

    [Setting(Title = "画质", Group = "渲染", Order = 1)]
    public QualityMode Quality { get; set; } = QualityMode.High;

    [Setting(Title = "最大缓存 (MB)", Minimum = 64, Maximum = 8192, Step = 64, Order = 2)]
    public int MaxCacheMb { get; set; } = 512;

    [Setting(Title = "模式", Control = SettingControl.RadioButtons)]
    public SomeMode Mode { get; set; }
}

public void Activate()
{
    var registration = context.AddSettingsPage<ExampleSettings>();
    // registration.Section 与自动生成页共享同一个 section；
    // 由插件上下文自动跟踪，卸载/重载时先移除页面与内容，再释放 section。
}
```

支持类型：`bool`、整数类型（不含 `ulong`）、`float/double/decimal`、`enum`、`string`。
控件：`Toggle`/`CheckBox`、`Numeric`/`Slider`、`ComboBox`（枚举）、`RadioButtons`、`ColorSwatches`、`TextBox`/`PasswordBox`/`MultiLineTextBox`/`Path`、`ColorPicker`。

`ColorSwatches` 要求枚举成员带 `[SettingSwatch("#RRGGBB", "#RRGGBB")]`（浅色/深色），渲染为横向圆形色板并带选中环。

### 自定义页面

```csharp
context.AddSettingsPage(new SettingsPageContribution
{
    Id = "python.repl",              // 插件内局部 id；helper 自动加 plugin.<id>.
    Title = "Python",
    Category = "插件",
    Order = 200,
    ContentFactory = () => new PythonSettingsView(...),
});
```

`SettingsPageContribution` 带 `[ExtensionPointId("layeron.settings.pages")]`；宿主在 `Program.cs` 中先定义扩展点，再加载插件。插件未实现 `[SettingsPage]` 或贡献非法/重复 id 时注册失败并回滚；插件名下的页面 id 必须以 `plugin.<pluginId>.` 开头。

## 4. ContentFactory 生命周期

由 `SettingsPageContentHost` 唯一负责：

1. 首次切到页面时惰性调用 `ContentFactory`，每个窗口会话每页最多调用一次；未访问的页面不会调用。
2. 内容缓存跨页面切换；切换只把 `Border.Child` 置空转移到新页面，不销毁旧内容。
3. 贡献移除（插件卸载/热重载）时，隐藏页与当前页的缓存内容都会先脱离可视树再 `Dispose`。
4. 关闭设置窗口时释放所有会话内容；每次打开设置窗口都是新会话（新窗口）。
5. 工厂返回 null/抛异常/返回已挂父级内容时，宿主改为显示错误文本，不向导航抛出；释放异常记录日志且不阻断其余清理。
6. 生成页的 `GeneratedSettingsPageView` 在同一个释放路径里取消订阅 section `Changed` 并释放根控件。
7. 窗口刷新时若同 id 贡献被热重载替换，旧贡献缓存内容强制释放，不复用旧插件类型控件。

## 5. 内置外观页

`AppearanceSettings` 本身就是自动生成页：

- 主题模式：`RadioButtons`（跟随系统/浅色/深色）。
- 强调色：`ColorSwatches`，9 个 MewUI 内置强调色的浅/深色圆形色板，选中项显示外圈。
- 页面与 Toolbar 调色板菜单读写同一个 `app.appearance` section；`AppearanceApplier` 是唯一调用 `SetThemeMode` / `SetAccent` 的地方。
- 启动后在主窗口 `Loaded` 应用持久化外观（MewUI 在 `Application.Run` 后才提供 `Application.Current`）。
- Toolbar 主题菜单底部提供“打开外观设置...”快捷入口。

## 6. 测试

- `Layeron.Contracts.Test/SettingsSchemaTests.cs`：特性描述、分组/排序、枚举与色板选项、非法配置。
- `Layeron.Core.Test/SettingsServiceTests.cs`：默认值覆盖与 only-override 保存、未知数据保留、共享句柄、非法值回退、损坏文件备份、Flush/Dispose 写入。
- `Layeron.App.Test/SettingsTests.cs`：内置外观页 schema、插件生成页/自定义页注册与重载/卸载、非法贡献回滚、`SettingsPageContentHost` 工厂惰性与释放、生成页订阅释放。
