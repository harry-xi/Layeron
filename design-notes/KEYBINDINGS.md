# 快捷键与交互手势

> 状态：已实现命令快捷键、交互手势、设置页录制、插件扩展点与切片视图接入。

## 1. 两类输入

| | 命令快捷键 | 交互手势 |
|---|---|---|
| 触发 | 键盘序列匹配，执行一次命令 | 指针事件发生时按当前修饰键 / 辅助键状态决定行为 |
| 模型 | MewUI `Command` + `KeySequence` | `InteractionGesture`：修饰键 + 可选按键 + `Wheel` / `LeftButton` / `RightButton` / `MiddleButton` / `Hold` / `KeyPress` |
| 范围 | 窗口命令作用域 | 交互上下文，如 `layeron.slice` |
| 示例 | `Primary+O`、`Primary+0`、`Primary+,` | `Shift+Wheel`、`Space+LeftButton`、`Primary+LeftButton` |

命令快捷键统一注册到主窗口的 MewUI `InputMap`，菜单与工具栏 Tooltip 通过 MewUI 的 `InputMapResolver` 读取当前生效快捷键。交互手势不进入 `CommandRouter`，由控件向 `InputBindingService` 查询当前匹配的动作。

## 2. 分层

| 位置 | 职责 |
|---|---|
| `Layeron.Contracts/Input` | `KeybindingSettings`（`commands` / `interactions` 覆盖表）、`InputKeys` 前缀与扩展点常量。 |
| `Layeron.Contracts.UI/Input` | `InteractionGesture` 解析/格式化/匹配逻辑、`CommandContribution`、`InteractionBindingContribution`、只读服务接口 `IInputBindingsService` 与插件 helper。 |
| `Layeron.App/Input` | `InputBindingService`（生效解析、冲突裁决、设置持久化、InputMap 同步）、`WindowInputStateTracker`、切片交互常量 `SliceInput`、设置页。 |
| `Layeron.App/Settings` | `KeybindingsSettingsPageView`：命令与交互列表、搜索筛选、录制、冲突确认、清除/恢复默认。交互编辑分为“修饰键勾选 + 录制键盘按键 + 鼠标动作下拉”三部分，不再使用界面内手势采集框。 |

## 3. 持久化

`app.keybindings` section：

```json
{
  "sections": {
    "app.keybindings": {
      "commands": {
        "layeron.file.open": ["Ctrl+Shift+O"],
        "layeron.view.reset": []
      },
      "interactions": {
        "layeron.slice.zoom": ["Primary+Wheel"],
        "layeron.slice.paint": ["Alt+LeftButton"]
      }
    }
  }
}
```

- 条目缺失 = 使用默认值；空数组 = 显式禁用；非空数组 = 用户覆盖。
- 只写入覆盖项，未知命令 / 动作 ID 与未知 section 属性保留。
- 快捷键以 MewUI 可移植形式保存（`Primary` / `Ctrl` / `Shift` / `Alt` / `Meta` + key）；交互手势保存规范形式（如 `Space+LeftButton`、`Primary+LeftButton`、`Primary`、`PageDown`）。
- 交互手势文本规则：单独按键（`PageDown`）表示**按下该键**；`Space+Hold` 表示按住辅助键状态；`Primary` 这类纯修饰键表示按住修饰键；带鼠标触发词表示修饰键/辅助键 + 鼠标动作。`Space+LeftButton` 中按键是按住辅助键，`LeftButton` 这类无键盘部分的手势直接触发鼠标动作。
- 非法单条覆盖记录 warning 并回退默认值。

## 4. 校验与冲突

### 命令快捷键

- 必须包含 `Ctrl` / `Alt` / `Meta`（或 `Primary`）修饰键，或使用 `F1`–`F24`；单个字母、纯方向键等拒绝。命令可通过 `AllowSpaceKey` 显式允许裸 `Space`（当前仅“全屏文档窗口”使用），其他无修饰键仍拒绝。
- 保留 `Primary+C/V/X/A/Z/Y`、`Primary+Shift+Z` 给文本编辑，不绑定到应用命令。
- 冲突包括完全相同序列与前缀遮蔽（`Primary+K` 与 `Primary+K, Primary+I`）。
- 优先级：用户覆盖 > 宿主默认 > 插件默认；同级按注册顺序。落败序列不写入 `InputMap`，设置页标出冲突与被覆盖状态。
- 清除快捷键只解除键盘映射，菜单 / 工具栏仍可执行命令。

### 交互手势

- 同一上下文、同一触发方式下：
  - 完全相同的条件（解析 `Primary` 后比较）为冲突，按相同优先级只保留胜出绑定；
  - 要求按键集合为另一个条件的子集时允许共存，匹配时**要求按键最多**的条件胜出（如 `Wheel` 与 `Shift+Wheel`，`LeftButton` 与 `Primary+LeftButton`）；
  - 同特异性时按注册顺序裁决。
- 宿主切片上下文默认动作：
  - `layeron.slice.step`：`Wheel`
  - `layeron.slice.zoom`：`Shift+Wheel`
  - `layeron.slice.pan`：`LeftButton`、`MiddleButton`
  - `layeron.slice.crosshair`：`RightButton`
  - `layeron.slice.previous`：`PageUp`（KeyPress）
  - `layeron.slice.next`：`PageDown`（KeyPress）
  - `layeron.slice.paint`：`Primary+LeftButton`
- 键盘切层：`MainWindow` 在 `Window.PreviewKeyDown` 中把按键交互路由给指针悬停的切片视图（没有悬停视图时交给当前获得焦点的切片视图）；`KeyPress` 精确匹配按键与修饰键。切层键在设置页与其他交互动作一样可改绑/禁用。
- 没有拖动冲突：鼠标按下时解析一次拖动动作并锁定到本次按下结束。平移过程中按下/松开临时画笔修饰键不会把平移变成绘制；绘制过程中松开修饰键仍持续到松开鼠标。中键提供不受修饰键影响的中立平移入口；需要 `Space+左键` 平移时可以在交互编辑器里额外配置。
- 全屏文档窗口：`layeron.view.fullscreenDocument`（菜单“视图 → 全屏文档窗口”）默认 `Space`，切换鼠标所在切片文档组（以及已最大化文档组）的最大化/还原状态；鼠标不在任何切片文档窗口内时按键不生效。
- 画笔状态（临时画笔键按住或正在绘制）时隐藏系统鼠标指针（`CursorType.None`），由屏幕空间画笔圆环作为替换指针；离开视图、窗口失活、绑定变更或绘制结束后恢复。
- 交互操作的像素更新采用增量方式：`SliceViewerState.MaskPainted` 只报告新加入的体素，`SliceViewControl` 只更新落在当前切片上的像素，避免每次鼠标移动重绘三个 512×512 视图。

## 5. 插件开放面

- 命令：`[ExtensionPointId("layeron.commands")] CommandContribution`，通过 `context.AddCommand(...)` 贡献；宿主创建 MewUI `Command`、在窗口 `CommandScope` 注册处理器并加入 `InputMap`。
- 交互动作：`[ExtensionPointId("layeron.interactions")] InteractionBindingContribution`，通过 `context.AddInteractionAction(...)` 贡献；动作 ID 与上下文自动限定为 `plugin.<pluginId>.*`，行为由插件自己的视图实现。
- 查询：宿主将 `InputBindingService` 作为 root contract `IInputBindingsService` 提供给插件；插件视图可读取生效交互绑定、调用 `TryMatchInteraction` / `TryMatchKeyPress` / `IsPointerConditionActive` 并订阅 `Changed`。
- 生命周期：贡献通过 `IPluginContext` 自动跟踪；卸载/热重载时移除命令处理器、`InputMap` 映射与交互动作，用户覆盖保留在 JSON 中并在重新加载后恢复生效。非法 / 重复 / 保留键默认值使插件激活失败并回滚。

## 6. 已知上游问题

MewUI `ManagedTextRunLines.AssembleRunLinesCore` 只把空白字符和 inline `BreaksLine` 当换行机会；无空格的中文段落放不下时直接在任意字素边界硬切，没有 UAX #14 / 中文禁则处理，导致 `。` 等收尾标点可能出现在行首。当前在应用文案层面通过缩短说明并避免句末标点换行来规避；彻底修复需要 MewUI 文本布局支持 CJK 禁则。
