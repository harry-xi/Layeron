# Layeron 实验性插件系统

这是一个**完全独立**的设计实验：不引用、不替换也不修改现有的 `Layeron.Plugin.*`、应用启动流程或任何插件。它的目的只有一个——用尽可能少的代码，把下一轮插件系统重构最想验证的四个概念跑通：

1. **显式依赖关系**：插件声明自己依赖谁，宿主负责排序、校验、级联卸载和级联热重载；依赖可以是必需的，也可以是可选的。
2. **应用生命周期插件**：随 App 启动、启用、关闭而运作，明确不支持热重载。
3. **插件发布的共享契约**：契约总是由插件发布；契约上下文沿依赖图生成，每个插件只拥有自己发布的契约，消费者沿祖先链解析，因此契约可以随发布者插件一起热更新，而树根（宿主 + App 插件）是不可变的。
4. **子加载器**：App 生命周期插件可以注册插件源，把自己的子插件带入同一套依赖图和生命周期。

系统本身是一个**库**（`Layeron.Plugin.Experimental`），演示宿主是另一个项目（`Layeron.Plugin.Experimental.Demo`），展示真实加载行为的插件又各自是独立项目：

```
Layeron.Plugin.Experimental/            插件系统库，不认识演示宿主、样例插件或任何 UI 框架
  Abstractions/        插件契约（IPlugin、context、registry、extension point、descriptor）
  Host/                插件管理器、依赖解析、collectible ALC、共享契约 ALC、元数据读取、插件源

Layeron.Plugin.Experimental.Demo/       可启动的演示宿主，也是控制台场景测试器
  Program.cs           运行全部场景；失败时返回非 0
  Scenarios/           宿主适配器、断言和场景
  Fixtures/            只用于管理器规则校验的内存测试替身
```

拆分的意义：宿主需要的 API（`PluginManager`、`IPluginContext`、`IPluginRegistry`、`PluginDescriptor`、`IExtensionPoint`…）全在库里，场景、断言、测试替身全在演示项目里。一个真实应用只需要引用库，不需要拖入控制台场景运行器。

`Layeron.Plugin.Experimental.Sample.*` 是真实插件、加载器和它们发布的契约，只用于验证程序集发现、真实依赖和真实卸载：

- `Sample.Actions.Api`：插件发布的扩展点契约（不是插件）
- `Sample.App`：发布契约的 App 生命周期插件（消息中枢 + 视图点）
- `Sample.Feature`：依赖 App 的可重载插件（观察者 + 自带视图）
- `Sample.Top`：依赖 Feature 的可重载插件
- `Sample.Metrics.Api`：**可重载插件**发布的契约，用来验证契约热更新
- `Sample.Metrics.Hub`：可重载插件，发布 metrics 契约并**隐式**创建扩展点
- `Sample.Metrics.Reader`：可重载消费者，同时声明一个缺失的可选依赖
- `Sample.Metrics.Rogue`：引用 metrics 契约但不依赖发布者，加载期必须被拒绝
- `Sample.Loader`：App 生命周期子插件加载器
- `Sample.Points`：自带 keyed 契约的插件
- `Sample.BadLoader`：可重载插件尝试当加载器，必须被拒绝
- `Sample.AppChildLoader`：App 插件尝试发布 App 生命周期子插件，必须被拒绝

`Demo/Fixtures/` 里的测试替身只用于“缺失依赖、环、版本不足”这类管理器的图规则；这些场景断言的是调度结果，不是程序集加载，所以用内存描述符更直接。除此之外没有插件实现留在插件系统库里。

## 核心不变量

整个系统围绕一条规则展开：

> **一个插件只会在它声明的所有依赖都已经加载之后被激活。**

排序、失败传播、级联卸载、热重载、App 生命周期都从这一条推导出来，而不是各写一套特例。

其余四条与它一起构成这套框架的可断言骨架：

| # | 不变量 | 靠什么保证 |
|---|---|---|
| 1 | 依赖全部加载后才激活 | `DependencyResolver` 拓扑排序 + `CheckDependencies` |
| 2 | 命名某个契约类型 ⇒ 它的发布者在你的祖先链上 | 强类型 + ALC 隔离 + 引用表审计（`ContractOwnership`） |
| 3 | 点的生命周期 = 契约类型身份的生命周期 | 点只能由契约发布者创建 |
| 4 | 注册只保证"提供了对象"，派生资源的创建/销毁是宿主的事 | 注册表不做额外承诺 |
| 5 | 所有注册随 context 释放逆序回滚，没有需要记住的 shutdown 方法 | `PluginContext` 的单一 undo 列表 |

第 2 条是这套系统里最强的一条：它不是约定，而是结构。程序集插件要写出 `ISampleObserver` 这个名字，引用表里就必然出现该契约程序集，`ContractOwnership.Plan` 就会要求它在发布者的下游；而 `ContractContext` 又会主动忽略宿主携带的同名程序集，所以不存在"私有副本"这个旁路。

## 概念边界

| 概念 | 角色 |
|---|---|
| `PluginDescriptor` | 插件的声明，也是加载后的公开描述：id、名称、版本、依赖、生命周期、来源 |
| `IPlugin` | 插件代码入口；context 由构造函数注入，`Activate` 是推荐的副作用点 |
| `IPluginContext` | 一次激活的作用域，拥有所有注册和回滚 |
| `PluginRuntime` | **宿主内部**的一次激活记录：descriptor + instance + context + ALC + 顺序，不是公开概念 |
| `PluginManager.Plugins` | 当前活动插件的 `PluginDescriptor`，按激活顺序排列 |

旧的 `LoadedPlugin` 名字没有保留。它把“运行时记录”和“公开插件视图”混在了一起；现在 `PluginRuntime` 只留在 `Host` 内部，持有实例、context、ALC 等可变对象，公开表面仍然是描述符。

完整清单见文末的「宿主 API」。

## 一次加载发生了什么

```
目录扫描（读 PE 元数据，不执行代码）
  → 候选集：完整依赖图，此时没有任何插件被激活
  → DependencyResolver：拓扑排序 / 缺依赖 / 环 / 版本 / App→可重载 违规
  → ContractOwnership：谁能发布哪个契约、引用是否可达其发布者
  → 逐个激活：每插件一个 collectible ALC，契约沿祖先链解析
  → Changed 事件：活动插件集合发生变化
```

`AddAssembly` 同时读两样元数据：插件元数据（`LayeronExperimentalPlugin*`）和**程序集引用表**。后者在运行任何代码之前就能回答“这个插件引用了哪些已部署契约”，是契约归属检查的输入——这也是为什么“把整个发现结果先加进候选集、再统一加载”是必需的：解析器必须在激活第一个插件之前看到完整的图。

引用图不健全的插件会被报告并**跳过激活**，而不是先报错再跑一次。

## 上下文注入

`IPluginContext` 是构造函数依赖，而不是 `Activate` 的参数：

```csharp
[Plugin("sample.feature")]
public sealed class SampleFeaturePlugin : IPlugin
{
    private readonly IPluginContext _context;

    public SampleFeaturePlugin(IPluginContext context) => _context = context;

    public void Activate()
    {
        _context.Registry.Contribute<ISampleObserver>(/* ... */);
    }
}
```

规则：

| 规则 | 原因 |
|---|---|
| 实例不可能在没有 context 的状态下存在 | 构造函数参数写入 `readonly` 字段，插件不需要 `null!`，也不需要“构造后再注入”的占位符 |
| 生命周期回调不接收 context | `OnLoad()` / `Activate()` / `OnEnable()` / `OnHostShutdown()` 都无参；context 只有一个来源 |
| 构造函数只保存 context、初始化字段 | 注册仍推荐放在 `Activate` / `OnLoad`。C# 无法禁止构造函数产生副作用，所以宿主把构造当作激活事务的一部分 |
| 构造函数失败会回滚 | 宿主先创建 context 再构造实例；构造抛出时释放 context，构造期间登记的贡献按逆序撤销，程序集插件的异常会解包后报告 |
| 构造函数不得让 `this` 逃逸 | 对象尚未构造完成；只能把引用交给 context 管理的作用域，不能交给外部长生命周期持有者 |
| 程序集插件必须有一个公开的 `(IPluginContext)` 构造函数 | 不提供无参回退；回退会重新制造“没有 context 的实例” |
| `Factory` 接收 context，且每次返回新实例 | 缓存实例会保留旧激活的 context |

这不是为了假装构造函数是纯的。恰恰相反：构造函数本来就是普通代码，无法强制纯；所以模型只保证能保证的部分——实例从出生起就绑定作用域，失败时整段回滚。注册仍推荐放在 `Activate`，但那是指南，不是宿主能验证的不变量。

## 加载后的插件描述

`PluginDescriptor` 既是激活前的**声明**，也是加载后的**公开描述**，没有第二套 `PluginInfo` 类型。身份字段非空，来源用统一的 `SourceId` 表示：

```csharp
public sealed record PluginDescriptor
{
    public const string HostSourceId = "host";

    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Version { get; init; }
    public required string ApiVersion { get; init; }            // 必须显式声明
    public string Description { get; init; } = "";              // 可选内容，但永不为 null
    public PluginLifetime Lifetime { get; init; }
    public IReadOnlyList<PluginDependency> Dependencies { get; init; }
    public string? AssemblyPath { get; init; }                  // 与 Factory 二选一
    public Func<IPluginContext, IPlugin>? Factory { get; init; } // 与 AssemblyPath 二选一
    public string SourceId { get; init; } = HostSourceId;       // 加载时由管理器写入
    public bool FromLoader => SourceId != HostSourceId;
}
```

- 宿主发现的插件 `SourceId == "host"`，`FromLoader == false`；
- 子加载器发现的插件 `SourceId` 就是源的 id，`FromLoader == true`；
- `ApiVersion` 必须显式声明，不再默认成宿主版本：程序集缺少该元数据会被跳过并告警，源返回空 `ApiVersion` 会作为加载失败；
- 只有 `AssemblyPath` / `Factory` 保留可空，因为它们本来就是二选一。

因此 UI、诊断或管理界面只需要依赖 `PluginDescriptor`，不需要再判断“这是程序集插件还是 loader 的子插件”。

## 扩展点身份

扩展点的默认身份就是**贡献类型本身**，调用点不再手写字符串。示例中的契约由插件发布在独立程序集里：

```csharp
// Layeron.Plugin.Experimental.Sample.Actions.Api
[ExtensionPointId("experimental.sample.observers")]
public interface ISampleObserver
{
    void OnMessage(SampleMessage message, Action<string> reply);
}

public sealed record SampleMessage(int Sequence, string From, string Text);
```

发布者可以按类型定义点，也可以不定义——第一次贡献会自动创建它：

```csharp
// Sample.App：定义点（可选），并订阅新观察者
var point = context.Registry.DefinePoint<IPluginView>(displayName: "Sample views");
context.Registry.Track(point.Subscribe(OnViewAdded, OnViewRemoved));
```

消费者只按类型贡献，不需要先查找点，也没有 null 要处理：

```csharp
// Sample.Feature：把实现注册到同一个共享契约上
context.Registry.Contribute<ISampleObserver>(new FeatureObserver(context.PluginId));
context.Registry.Contribute<IPluginView>(new FeatureView(context.PluginId));   // 点由 App 发布，直接贡献
```

如果点还不存在，`Contribute` 会在**契约发布者**调用时隐式创建它；非发布者调用会失败并说明谁才有资格创建。规则见下面的“隐式定义与归属”。

贡献者身份不需要写进契约。`Contribute` 时注册表已经把 `context.PluginId` 记录为所有者，`point.Contributions` 把值和所有者一起暴露出来：

```csharp
foreach (var contribution in point.Contributions)
    Console.WriteLine($"{contribution.OwnerPluginId} -> {contribution.Value}");

// 订阅 Added 回调时拿到的也是带所有者的贡献
context.Registry.Track(point.Subscribe(contribution =>
    Console.WriteLine(contribution.OwnerPluginId)));
```

这样消息来源由宿主在注册时确定，而不是由插件在契约里自报；契约也可以少一个与扩展机制无关的成员。

没有 `[ExtensionPointId]` 时会退化为类型全名。只有同一个契约需要多个互相独立的点时，才额外传一个局部 key。契约也可以完全由插件自己携带，宿主不引用它：

```csharp
// Sample.Points：契约和定义都在插件程序集里
[ExtensionPointId("experimental.demo.notes")]
public sealed record DemoNote(string Text, string SourcePluginId);

context.Registry.DefinePoint<DemoNote>("left", "Left notes");
context.Registry.DefinePoint<DemoNote>("right", "Right notes");
context.Registry.Contribute(new DemoNote("left", context.PluginId), "left");
```

此时点 id 自动变成 `experimental.demo.notes#left`。宿主通过非泛型视图检查，不需要编译期依赖插件契约：

```csharp
var left = manager.GetPoint("experimental.demo.notes#left");
Check.Equal("Layeron.Plugin.Experimental.Sample.Points", left.ContributionType.Assembly.GetName().Name, ...);
```

这样常见场景完全不需要字符串，复杂场景也只需一个局部 key，而不是一个全局点 id。

### 隐式定义与归属

一个点属于**发布它契约的插件**，而不是属于第一个提到它的插件。`PointRegistry` 通过"这个类型来自哪个契约上下文"推出发布者：

| 类型所在程序集 | 发布者 | 谁能创建点 |
|---|---|---|
| 插件发布的契约（`plugins.shared`） | 该插件 | 该插件（App 插件发布的则是 root，永不重载） |
| 宿主携带（默认 ALC） | `host` | 只有宿主 |
| 插件自己的程序集（如 `Sample.Points` 的 `DemoNote`） | 该插件 | 该插件 |

于是：

- `DefinePoint` 和隐式创建走同一份检查：owner 必须是契约发布者，否则抛错。所以点的生命周期恒等于契约的类型身份，可重载发布者重建契约时点和它的贡献一起重建；
- 消费者**不能**创建点——它只能向已存在的点贡献。这避免了"消费者先建点、自己卸载时把别人的贡献一起带走"；
- keyed 点仍然需要显式 `DefinePoint`：key 是唯一可能写错的字符串，隐式创建只覆盖默认（keyless）点。

贡献之所以能被可靠抽走，靠的是已有的依赖规则而不是额外检查：引用某契约就必然依赖它的发布者，因此发布者卸载时贡献者一定先被卸载。`Sample.Metrics.Rogue` 就是这条规则的否定样本：它引用了 metrics 契约却没有声明依赖，加载期直接失败。

### 单值槽（能力服务）

大多数只有单个实现者的契约是**能力槽**：要么有一个实现，要么没有。它仍然是同一个点表里的一条记录，只是多了基数策略：

```csharp
// 宿主声明一个槽（契约是宿主携带的，所以只有宿主能建）
manager.Points.DefinePoint<IHostClock>("Host clock", cardinality: ExtensionPointCardinality.Single);

// 提供者（任何依赖它的插件）
context.Registry.Provide<IHostClock>(new SystemClock());

// 消费者：不再从集合里取，也没有"多个里挑一个"的歧义
var optional = context.Registry.TryGet<IHostClock>();
var required = context.Registry.Require<IHostClock>();   // 缺失即激活失败
```

| 情形 | 行为 |
|---|---|
| 第二个活跃提供者 | 注册时失败（进 `LoadReport.Failed`），不会在读侧静默挑一个 |
| 槽为空 | `TryGet` 返回 `null`，`Require` 抛错，`GetSingle` 返回 `null` |
| 点上有多个贡献 | `GetSingle` / `TryGet` / `Require` 抛错并列出各贡献者 |
| `Provide` 用于集合点 | 拒绝：单值与集合不能混用 |

比"读时发现两个再抛"更早：冲突在第二个插件激活时就进入加载报告，而不是等人来读。

### 插件自带视图（GUI 基础）

宿主 UI 框架尚未确定，所以契约刻意不引用任何 UI 类型：

```csharp
// Sample.Actions.Api：由 App 插件发布
[ExtensionPointId("experimental.sample.views")]
public interface IPluginView
{
    string Title { get; }
    object CreateView();   // 插件在自己的 ALC 里创建窗口/控件
}
```

三条由归属关系推出、与具体框架无关的规则：

1. `CreateView` 在插件加载上下文里执行，返回对象可以是插件自己的类型——这正是"插件自带窗口"的含义；
2. 返回对象归宿主持有：插件不得缓存，宿主在贡献被撤销时必须丢掉所有引用；
3. 注册只保证"提供了对象"。创建、显示、关闭、销毁由宿主处理，失败由调用者负责；注册表不额外承诺任何东西。

一个部署前提：**UI 框架程序集必须宿主携带**。`PluginLoadContext` 只有在默认 ALC 已加载同名程序集时才回退到宿主副本，否则插件目录里的私有副本会被加载，控件类型身份分裂、宿主无法显示。

## 插件间消息与状态

共享契约不是只能用来“收集静态列表”。示例里的 App 插件是消息中枢：

1. App 在 `OnLoad` 定义 `ISampleObserver` 点，并订阅 `Added`；
2. Feature/Top 激活时把自己注册为观察者，注册表记录贡献者 id；
3. App 用 `contribution.OwnerPluginId` 作为来源，向所有观察者广播 `welcome`；
4. 观察者通过 `reply` 回调把 `feature-ack` / `top-ack` 发回中枢；
5. 中枢把回复继续广播给其他观察者，并把每条消息写入自己的 transcript 和递增序号。

App 用一个**队列**发布消息，而不是在 `OnMessage` 里递归广播。这样两个插件互相回复也不会无限递归，同时一个观察者抛异常不会中断其他插件。

运行时 trace 类似：

```text
sample.app:message:1:sample.app:welcome sample.feature
sample.feature:receive:1:sample.app:welcome sample.feature
sample.app:message:2:sample.feature:feature-ack welcome sample.feature
sample.app:message:3:sample.app:welcome sample.top
sample.top:receive:3:sample.app:welcome sample.top
sample.app:message:5:sample.top:top-ack welcome sample.top
sample.app:transcript:5
```

这里状态真正发生了变化：消息序号、transcript 长度和观察者集合都由 App 插件维护；卸载 Feature/Top 会通过 context 自动移除对应的观察者，重新加载后会重新注册并收到新的消息。

## 共享契约模型

这是本实验里最接近现有 App 的部分。核心判断只有一句：

> **契约不是宿主资产，而是插件的产物。一个契约由某个插件发布，所以"更新契约"和"热更新发布它的插件"是同一件事。**

契约项目仍然由发布它的插件引用，但**不复制进插件自己的输出目录**：

```xml
<!-- Sample.App / Sample.Feature / Sample.Top -->
<ProjectReference
    Include="..\Layeron.Plugin.Experimental.Sample.Actions.Api\Layeron.Plugin.Experimental.Sample.Actions.Api.csproj"
    Private="false" />
```

发布者插件在程序集元数据里声明自己发布了哪些契约，契约项目把自己部署到宿主输出目录的 `plugins.shared`：

```xml
<!-- Sample.App：声明契约归属 -->
<AssemblyMetadata Include="LayeronExperimentalPluginContracts"
                  Value="Layeron.Plugin.Experimental.Sample.Actions.Api" />
```

```
Layeron.Plugin.Experimental.Demo/bin/Debug/net10.0/
  plugins.shared/
    Layeron.Plugin.Experimental.Sample.Actions.Api.dll
    Layeron.Plugin.Experimental.Sample.Metrics.Api.dll
```

### 结构与依赖树一致：一条 DAG，两种上下文

契约上下文不是"把共享契约的插件合并成一个组"，而是**沿着依赖图长出来的**：

```
RootContractContext         (App 插件发布, 非 collectible, 永不替换)
  └── PluginContractContext (可重载插件发布, collectible, 随发布者子树重建)
        └── PluginLoadContext (每插件一个, 只装插件本体 + 私有依赖)
```

- **每个插件只拥有自己发布的契约**；没发布契约的插件没有上下文。
- 消费者**不复制、不合并**祖先的上下文，而是在解析时按拓扑顺序询问自己的祖先：
  `自己 → 祖先（依赖优先）→ 宿主携带 → 私有目录`。
- 两个互不依赖的插件永远不会共享上下文；而任何需要看到同一契约的两个插件，必然都在发布者的下游（由下面的规则强制），于是它们沿祖先路径解析到同一个 `Type`。

这比"按契约引用合并成连通分量"更细：重载一个中间插件只重建**它自己的子树**，祖先的契约身份完全不动。

### 树根是不可变的，而且是不同的类型

根 = `host`（宿主携带的程序集，驻留 default ALC）+ 所有 App 生命周期插件发布的契约。

它不是"同一个上下文类里的一个 pinned 标记"，而是**独立的类型** `RootContractContext`：

- 非 collectible，进程生命周期内一直映射；
- 不在任何释放路径里（`ReleasePluginContractContext` 只接受 `PluginContractContext`）；
- 没有任何 API 把它当作更新目标 —— **"更新根"这件事无法表达，而不是被拒绝。**

App 阶段一结束，`FreezeContractRoots()` 把根**封存**：

```csharp
Check.True(manager.ContractRootsFrozen);          // App 阶段之后
Check.Sequence(manager.ContractRoots, "host", "sample.app");
```

之后根集合不会再变，下面的可重载子树可以任意重建。

### 三条由根推出、并在加载期强制执行的规则

| 规则 | 为什么 |
|---|---|
| App 插件不得引用可重载插件发布的契约 | 否则根会绑定到一个可被替换的类型，根的不可变性就破了 |
| 引用了某个契约，必须（直接或传递）依赖它的发布者 | 否则发布者可以先卸载，消费者仍持有陈旧类型；也保证解析链能到达发布者 |
| 同一契约只能有一个发布者 | 两个发布者就是两个上下文，也就是两个类型 |

三条都在 `ContractOwnership` 里检查，违反的插件**加载失败**并给出原因，而不是产生一个静默空扩展点。

一个工程上的注意点：如果宿主侧代码把契约类型当作泛型实参保存下来（例如 `ExtensionPoint<IMetricSink>` 实例、缓存了 `Type` 的字典），相应的上下文会被它钉住而无法回收。功能上仍然正确（重建会得到新的类型身份），只是旧的一份会滞留到进程结束。宿主应当只通过非泛型视图（`IExtensionPoint`）长期持有契约。

### 契约热更新：就是热更新发布者插件

1. 可重载发布者卸载时，它的 `PluginContractContext` 被 `Unload()`；
2. 下次激活时从 `plugins.shared` **重新读盘**创建；
3. 读盘那一刻拿到新 DLL，于是整条子树绑定到新的 `Type`。

显式入口只是把这件事做成可调用、可测试的形式：

```csharp
manager.Reload("sample.metrics");               // 发布者 + 它的整棵子树
var report = manager.ReloadChangedContracts();  // 扫目录，只处理可重载发布者
// report.ChangedContracts      变化的契约名
// report.ReloadedPlugins       被重载的发布者（含子树）
// report.RootContractsChanged  属于根的契约：只报告，重启宿主才生效
// report.UnpublishedContracts  没有发布者的部署
// report.Failures              重建后仍加载失败的插件
```

变化检测读的是 PE 元数据里的 **MVID**（`ModuleVersionId`），不加载程序集、不执行插件代码、也不产生需要保活的类型身份。目录监听（`FileSystemWatcher` + 防抖 + 文件占用重试）刻意留到这一层稳定之后再做薄壳。

### 分发方式

契约是插件发布物，所以部署布局也按这个来：

- 发布者插件项目把契约 DLL 部署到 `plugins.shared`（见上面的 `DeploySharedContract` target）；
- 宿主只扫描目录并读元数据，不引用任何具体契约程序集；
- 一个契约升级 = 发布者插件及其契约一起换目录，然后调用 `ReloadChangedContracts()`；
- 宿主**不会就地覆盖已映射的 DLL**（Windows 上做不到）：可重载契约靠子树重建后从新目录读盘，根契约则只能重启宿主。测试用另一个部署目录来模拟一次真实升级，并据此断言"根契约只报告、不重载"。

## 子加载器

子加载器示例本身是一个独立插件项目 `Layeron.Plugin.Experimental.Sample.Loader`。它实现 App 生命周期插件，在 `OnLoad` 中注册 `IPluginSource`，宿主把源发现的所有插件加入同一张依赖图。

```csharp
[Plugin("sample.loader")]
public sealed class SampleLoaderPlugin : IApplicationPlugin
{
    private readonly IPluginContext _context;

    public SampleLoaderPlugin(IPluginContext context) => _context = context;

    public void OnLoad()
    {
        _context.Registry.AddPluginSource(new SampleChildSource());
    }

    // Activate / OnEnable / OnHostShutdown ...
}
```

示例源提供两个子插件：

- `child.one` 依赖 `sample.loader`；
- `child.two` 依赖 `child.one`。

源返回的描述符和程序集插件一样携带完整字段：

```csharp
private static PluginDescriptor Child(string id, string name, string dependency) => new()
{
    Id = id,
    Name = name,
    Version = "1.0.0",
    Description = "Child plugin discovered by the sample loader.",
    ApiVersion = PluginApi.Version,
    Dependencies = [new PluginDependency(dependency)],
    Factory = context => new SampleChildPlugin(context)
};
```

`SourceId` 不需要源自己填，管理器会用注册源的真实 id 覆盖它；`Name` / `ApiVersion` 只在为空时才补默认值。所以加载后的公开视图没有“子插件少字段”的问题：

```csharp
var children = manager.Plugins.Where(plugin => plugin.FromLoader);
// child.one: SourceId = "sample.loader.children", Name = "Sample Child One", Version = "1.0.0", ...
```

它们按普通的拓扑顺序激活。`ReloadSource("sample.loader.children")` 会卸载整个子插件子树，重新枚举源，再装回来：

```text
Loaded plugin 'sample.loader' (Application).
Loaded plugin 'child.one' (Reloadable) via source 'sample.loader.children'.
Loaded plugin 'child.two' (Reloadable) via source 'sample.loader.children'.

ReloadSource("sample.loader.children"):
Unloaded plugin 'child.two' (reload of source 'sample.loader.children').
Unloaded plugin 'child.one' (reload of source 'sample.loader.children').
Loaded plugin 'child.one' ...
Loaded plugin 'child.two' ...
```

这里有两个刻意的限制：

1. **加载器必须是 App 生命周期。** 加载器拥有一个动态子集，如果它自己也能热重载，就要在运行时卸载并重建任意子图，和依赖级的级联重载叠在一起会非常难推理。固定加载器生命周期后，热重载只发生在职责明确的子插件和 `ReloadSource` 上。
2. **源只能发现可重载插件。** App 插件属于宿主启动契约，必须出现在初始候选集里，不能由运行中的源动态发布。

因此这个实验支持**一层子加载器**：App 插件加载子插件，子插件不能继续当加载器。`ReloadSource` / `ReloadAllSources` 负责子树重建；直接 `Unload` 某个子插件会被尊重，不会被源自动复活，直到源显式重载。

## 依赖关系

依赖写在 `PluginDescriptor.Dependencies` 里，宿主在运行任何插件代码之前就能看到完整的图：

```csharp
manager.Add(new PluginDescriptor
{
    Id = "sample.feature",
    Name = "Sample Feature",
    Version = "1.1.0",
    ApiVersion = PluginApi.Version,
    Dependencies = [new PluginDependency("sample.app", "1.0.0")],
    Factory = context => new FeaturePlugin(context)
});
```

规则：

| 情况 | 行为 |
|---|---|
| 依赖已加载 | 依赖先激活，再激活依赖者 |
| 依赖缺失 | 依赖者失败，不会部分启动 |
| 可选依赖缺失 | 依赖者正常激活，不建边、不校验版本 |
| 依赖版本不足 | 依赖者失败，版本用 `System.Version` 比较 |
| 出现环 | 环中所有插件失败 |
| 卸载被依赖的插件 | 所有已加载的传递依赖者一起按逆序卸载 |
| 热重载被依赖的插件 | 依赖者子树一起卸载并按拓扑顺序重新激活 |
| App 插件依赖可重载插件 | 拒绝（会破坏"App 插件不可卸载"的保证） |

依赖顺序是稳定的：同一层内按插件 id 排序，测试可以断言确定的激活顺序。

## 可选依赖

可选依赖改变**只有"缺失"这一种情况**的含义：

```xml
<AssemblyMetadata Include="LayeronExperimentalPluginDependencies"
                  Value="sample.metrics@1.0.0;?sample.optional@1.0.0" />
```

```csharp
public sealed record PluginDependency(string Id, string? MinimumVersion = null, bool Optional = false);
```

规则：

| 状态 | 行为 |
|---|---|
| 缺失 | 不失败、不建边、不参与版本校验 |
| 存在 | **完全等价于必需依赖**：参与排序、版本校验、级联卸载/重载 |

"存在即真边"是刻意的：插件一旦绑定了一个依赖实例，就不能在它被替换后继续运行，否则"插件永远观察不到陈旧依赖"这条不变量就破了。可选只表示"我可以没有它启动"，不表示"我可以容忍它在运行中消失"。

插件在激活时探测：

```csharp
var optional = context.GetDependency("sample.optional");
if (optional is not null)
{
    // 只在 provider 真的加载过时走这条分支。
}
```

`IPluginContext.GetDependency(id)` 返回 `PluginDescriptor?`，必需和可选依赖都可以查；不需要为了"能力探测"再发明一个共享契约类型。

**后出现的可选依赖不会自动重载依赖者。** 用户装上 provider 之后，已经激活的 consumer 仍按"不存在"运行，直到显式 `Reload("consumer")`。这样一次安装不会引发隐式的卸载风暴，行为可预测。

## 应用生命周期插件

`PluginLifetime.Application` 的插件实现 `IApplicationPlugin`，回调顺序固定：

```
按依赖顺序，每个 App 插件: OnLoad -> Activate
所有 App 插件: OnEnable
之后才激活所有可重载插件

Shutdown:
  卸载所有可重载插件（逆依赖顺序）
  App 插件 OnHostShutdown（逆依赖顺序）
  释放 App context
```

约束：

- `Unload` / `Reload` 对 App 插件返回 `false`，并记录警告。
- App 插件必须在第一次 `LoadAll()` 之前加入；之后加入会被拒绝，避免“启动到一半又出现一个 App 插件”。
- App 插件只能依赖 App 插件。

其他设计仍保持现有系统的基本形状：

- `IPlugin.Activate()` 是推荐的注册入口，context 只从构造函数来；
- 注册即副作用，context 释放时按**逆序**自动回滚；
- `DefinePoint<T>` / `Contribute<T>` / `Provide<T>` 支持跨插件扩展点，点身份由契约类型和可选 key 自动派生，点归其契约发布者所有；
- 程序集插件在独立的 collectible `AssemblyLoadContext` 中加载；
- 插件发布的契约由发布者自己的上下文承载：App 插件发布的是非 collectible 的根上下文，可重载插件发布的是随其子树重建的 collectible 上下文；
- 宿主已有程序集（包括 `IPlugin` 契约）始终从默认上下文解析，保证插件入口类型只有一份。

## 写一个插件

最小完整例子（真实样例见 `Sample.Feature`）：

```csharp
[Plugin("sample.feature")]
public sealed class SampleFeaturePlugin : IPlugin
{
    private readonly IPluginContext _context;

    public SampleFeaturePlugin(IPluginContext context) => _context = context;

    public void Activate()
    {
        // 向契约发布者已定义的点贡献实现；点不存在时只有发布者能隐式创建
        _context.Registry.Contribute<ISampleObserver>(new FeatureObserver(_context.PluginId));

        // 插件自带视图：对象在自己的 ALC 里创建，宿主拥有它
        _context.Registry.Contribute<IPluginView>(new FeatureView(_context.PluginId));

        // 本地清理：随 context 释放自动执行，不需要 shutdown 方法
        _context.Registry.Track(new ActionDisposable(() => Record("Dispose")));
    }
}
```

```xml
<AssemblyMetadata Include="LayeronExperimentalPluginId" Value="sample.feature" />
<AssemblyMetadata Include="LayeronExperimentalPluginName" Value="Sample Feature" />
<AssemblyMetadata Include="LayeronExperimentalPluginVersion" Value="1.0.0" />
<AssemblyMetadata Include="LayeronExperimentalPluginApiVersion" Value="1.0" />
<AssemblyMetadata Include="LayeronExperimentalPluginLifetime" Value="reloadable" />
<AssemblyMetadata Include="LayeronExperimentalPluginDependencies" Value="sample.app@1.0.0;?another.plugin@2.0.0" />
```

入口类的命名空间任意，宿主按元数据发现、按 `[Plugin]` 特性或 `IPlugin` 实现找到唯一入口类型，并要求它有一个公开的 `(IPluginContext)` 构造函数（无无参回退）。

## 程序集插件元数据

无需执行插件代码即可发现插件。示例项目的 `.csproj` 中：

```xml
<AssemblyMetadata Include="LayeronExperimentalPluginId" Value="sample.feature" />
<AssemblyMetadata Include="LayeronExperimentalPluginName" Value="Sample Feature" />
<AssemblyMetadata Include="LayeronExperimentalPluginVersion" Value="1.0.0" />
<AssemblyMetadata Include="LayeronExperimentalPluginApiVersion" Value="1.0" />
<AssemblyMetadata Include="LayeronExperimentalPluginLifetime" Value="reloadable" />
<AssemblyMetadata Include="LayeronExperimentalPluginDependencies" Value="sample.app@1.0.0;?another.plugin@2.0.0" />
<AssemblyMetadata Include="LayeronExperimentalPluginContracts" Value="Layeron.Plugin.Experimental.Sample.Feature.Api" />
```

`ApiVersion` 是必填项：缺少该元数据的程序集会被跳过并记录警告，不会被当成当前 API 版本。`Lifetime` 取 `reloadable` 或 `app`。依赖格式为 `id` 或 `id@最低版本`，前缀 `?` 表示可选，用分号分隔。`Contracts` 列出该插件发布到 `plugins.shared` 的契约程序集简单名。

## 运行

先构建专门为本实验准备的一套解决方案：

```powershell
dotnet build Layeron.Plugin.Experimental.slnx
dotnet run --project Layeron.Plugin.Experimental.Demo --no-build
```

`Layeron.Plugin.Experimental` 是插件系统库；`Layeron.Plugin.Experimental.Demo` 是可启动的演示宿主，同时充当控制台场景测试器：它加载真实插件程序集、执行断言并在失败时返回非 0，不走 `dotnet test`。

演示会依次运行：

1. 真实程序集的共享契约 + 依赖链 + 插件间消息/回复 + App 生命周期 + 拒绝卸载应用插件 + 级联卸载 + 热重载 + 泄漏检查；
2. App 插件回调顺序；
3. 构造函数注入：context 在构造、激活、释放三个阶段是同一个对象，构造函数失败会回滚；
4. 类型驱动的扩展点身份，以及同一契约的多个 keyed point；
5. 隐式建点：可重载发布者贡献第一个实现时创建点，依赖它的消费者贡献到同一个点，重载/卸载时点随契约一起重建、消失；`Sample.Metrics.Rogue` 验证“引用契约却不依赖发布者”会在加载期失败；
6. 单值槽：`Provide` / `TryGet` / `Require`，第二个提供者被拒、槽清空后读到 `null`、`Provide` 不能用于集合点、非发布者不能隐式建点；
7. 插件自带视图：插件在自己的 ALC 里创建控件对象，宿主读取；卸载时贡献被撤销、宿主不保留对象、无泄漏；
8. 子加载器、子插件依赖、`ReloadSource` 子树重建，以及由真实程序集 `Sample.BadLoader` / `Sample.AppChildLoader` 验证的加载器生命周期限制；
9. 契约上下文沿依赖图生成、树根固定、缺失的可选依赖可被观察；
10. 契约热更新：换一份部署目录，`ReloadChangedContracts()` 重载发布者及其子树，消费者绑定到新的契约类型身份；
11. 根契约只报告不重载（`RootContractsChanged`，需重启宿主）；
12. 可选依赖：缺失可激活、存在即真边、后安装不自动重载、存在时仍校验最低版本；
13. 缺失依赖、环、版本不足、App→可重载依赖、启动后新增 App 插件等失败路径。

全部通过时退出码为 `0`。

## 宿主 API

宿主只需引用库，不需要演示项目的任何东西：

| 类型 | 作用 |
|---|---|
| `PluginManager` | 发现、排序、激活、卸载、重载、Shutdown |
| `PluginManagerOptions` | `EnforceApiVersion` / `VerifyUnload` / `SharedPluginDirectory` |
| `PointRegistry` | 扩展点表；宿主自己的点用 `Points.DefinePoint` |
| `IPluginHostServices` | 宿主反向提供给插件的能力（日志 + `GetService<T>`） |
| `PluginDescriptor` / `PluginDependency` / `PluginLifetime` | 插件的声明与公开描述 |
| `LoadReport` / `ContractUpdateReport` / `PluginFailure` | 每次操作的结构化结果，`Success` 即“无失败” |
| `IExtensionPoint` | 不引用契约程序集的非泛型视图（诊断 / UI） |
| `ContractFileInfo` | 不加载程序集读 PE 元数据（契约变化检测用） |

`PluginManager` 的公开面：

| 成员 | 用途 |
|---|---|
| `Add` / `AddAssembly` / `LoadDirectory` / `LoadAll` | 候选与加载 |
| `Plugins` / `LoadedIds` / `IsLoaded` / `Describe` | 活动插件视图 |
| `Unload` / `Reload` / `ReloadSource` / `ReloadAllSources` | 卸载与热重载 |
| `RefreshContracts` / `ReloadChangedContracts` / `ContractContexts` / `ContractRoots` / `ContractRootsFrozen` | 契约树与热更新 |
| `SourceIds` | 已注册的插件源 |
| `Points` / `GetPoint<T>` / `GetPoint(id)` / `PublisherOf` | 扩展点与归属查询 |
| `Changed` | 活动集合变化事件（物化/刷新列表的时机） |
| `Shutdown` / `Dispose` / `VerifyUnloaded` | 生命周期与泄漏检查 |

插件插件只拿到两个接口：`IPluginContext`（`PluginId`、`Descriptor`、`Services`、`Registry`、`PluginDirectory`、`GetDependency`）和 `IPluginRegistry`（`DefinePoint` / `GetPoint` / `Contribute` / `Provide` / `TryGet` / `Require` / `Track` / `AddPluginSource`）。

## 读取时机

系统不承诺“任意时刻可读”，只定义四个合法窗口；API 的作用是让这些窗口内使用方便，而不是让其他位置也安全：

| 窗口 | 谁在读 | 为什么有效 |
|---|---|---|
| 自己的 `Activate` / `OnLoad` 内 | 插件 | 声明的依赖已激活 |
| `Changed` 之后 | 宿主 / App 插件 | 所有插件已进入活动集合 |
| `Added` / `Removed` 回调内 | 任何订阅者 | 点自己维护集合一致性 |
| 一次性 `Items` 快照 | 任何插件 | 只在本次回调内有效，跨时机持有要靠订阅 |

一个结果：贡献者**可以缓存**拿到的实例。安全条件不是“不缓存”，而是“持有者的生命周期 ⊆ 被持有者的子树”，而这恰好等价于“声明了依赖”——级联卸载会先卸掉持有者。真正不安全的是“缓存不存在”（用本地默认实现兵分两路），所以需要的服务应当声明依赖，让缺失在激活期就失败，而 `T?` 的 null 分支在正常运行中不可达。

## 有意省略的部分

为了把设计问题暴露清楚，这个实验刻意没有实现：

- 嵌套加载器（加载器再发现加载器）；当前限制为一层，App 插件加载可重载子插件；
- 插件源发现 App 生命周期插件；
- 契约的并行版本矩阵（同一个契约同时保留多个版本供不同子树选择）、插件商店/签名；
- `FileSystemWatcher` 驱动的自动契约更新；目前由显式 `ReloadChangedContracts()` 触发，watcher 是它之上的薄壳；
- UI 工具面板、菜单、文档等具体宿主贡献类型；
- 嵌套子作用域；
- 通用 DI 容器：构造函数只接收唯一的 `IPluginContext`，不解析任意服务；
- 构造函数纯度校验：宿主无法阻止构造函数产生副作用或让 `this` 逃逸，只保证 context 作用域的回滚。

这些都可以在核心不变量稳定之后再逐层加回，而不影响本实验已经验证的依赖和生命周期模型。
