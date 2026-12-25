# 通用 Blob 存储原语 API（工程库 / 插件）

> 状态：提案（API 契约优先，存储实现细节可调整）
> 相关：`design-notes/3D_MODEL_STORAGE.md`、`design-notes/SQLITE_STORAGE_MIGRATION.md`
> 目标：为插件和宿主内部的非结构化数据提供一组一致、可流式、可去重、可配额、可回收的 **Blob 原语**。
> 注意：本文只定义“字节存储”这一层；插件自有 SQLite 表、对象系统、结构化查询是另一层，见第 9 节，暂不展开。

## 0. 职责边界：机制 vs 策略

这层 API 的原则是**宿主提供机制，插件决定策略**：

| 机制（宿主） | 策略（插件） |
|---|---|
| 分块、落盘、SQLite schema、WAL | key 命名与版本约定 |
| 去重、引用计数、GC | 是否压缩、用哪种 codec |
| 原子提交、staging、崩溃恢复 | chunk 大小（在允许范围内） |
| 流式/范围读、pin | 生命周期分级（Persistent/Cache/Temp） |
| 配额统计、缓存驱逐 | 缓存缺失如何处理 |
| namespace 隔离、key 校验 | 内容格式、校验、迁移 |
| 内容哈希、完整性校验 | 是否需要事务、事务边界 |
| 导出/备份/卸载清理 | 插件自有表的 schema 与查询 |

换句话说：**宿主不猜测数据性质，也不替插件做压缩/缓存/结构决策；宿主只保证存储是安全、紧凑、可回收、可迁移的。**


## 1. 目标

- 一套 API 覆盖从几字节到数 GB 的二进制数据。
- 默认**流式**，不要求把大 Blob 整个读进内存。
- 支持顺序读写和**随机范围读**（`ReadAt`）。
- 命名空间隔离：插件只能看到自己的 key。
- 内容去重、引用计数、原子替换、崩溃后可回收。
- 生命周期分级：持久 / 缓存 / 临时。
- 配额与用量可查询；缓存可驱逐。
- **压缩、chunk 大小、缓存策略由插件决定**；宿主只执行选定的 codec。
- 实现可基于 SQLite，但 API 不暴露 SQLite 类型。
- 插件通过现有 `IPluginServices` 以可选能力获取，不污染核心契约。

## 2. 非目标

- 不做通用对象数据库、查询语言或目录树语义。
- 不做跨插件的隐式共享；共享需要显式授权（后续）。
- 不在 Blob 层保存密码/API key；那属于 `SecureApiKeyStore`。
- 不保证静态加密；工程文件本身是否加密是另一层决策。
- 不做自动版本历史；需要历史时由插件用带版本号的 key 或事务自行实现。
- **不替插件自动判断是否压缩**；插件显式选择 codec。
- **不定义插件自有表/对象系统**；那是第 9 节的方向，后续单独设计。

## 3. 设计原则

1. **命名条目 → 不可变资产**  
   插件看到的是“可变的命名 key”；底层是“按内容哈希去重的不可变资产”。替换一个 key 只切换引用，不重写其他 key 的数据。

2. **流式优先**  
   大文件的入口是 `IBlobWriter`/`Stream`/`PipeReader`，出口是 `IBlobReader`/`Stream`；`ReadAllAsync` 只是带大小上限的便利方法。

3. **范围读是一等公民**  
   `ReadAsync(offset, buffer)` 直接定位，不要求从头解压。实现按 chunk 存储，chunk 大小可由插件在允许范围内选择。

4. **分级生命周期**  
   `Persistent`（随工程保存/导出）、`Cache`（可驱逐、可丢失）、`Temp`（工程关闭时删除）。插件显式声明，默认持久。

5. **事务与可见性**  
   多个 Blob 的写入可以放在一个事务里；提交前对其他人不可见。崩溃留下的 staging 数据由 GC 清理。

6. **默认隔离，显式共享**  
   插件只能访问自己的 namespace；去重是透明的，但不授予读取别人内容的能力。

## 4. API 契约（C# 草案）

命名空间建议：`Layeron.Plugin.Abstractions.Storage`。

```csharp
public readonly record struct BlobKey
{
    public string Value { get; }
    public static BlobKey From(string value);   // 校验并规范化
    public override string ToString() => Value;
}

public enum BlobClass
{
    Persistent,
    Cache,
    Temp,
}

public sealed record BlobCreateOptions
{
    public string? ContentType { get; init; }                 // MIME，仅提示
    public BlobClass Class { get; init; } = BlobClass.Persistent;

    // 策略由插件决定：宿主不自动猜测是否值得压缩。
    public string Codec { get; init; } = BlobCodecs.None;     // "none" / "gzip" ...
    public int? ChunkSize { get; init; }                      // 在宿主允许范围内；null=默认

    public bool Deduplicate { get; init; } = true;
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
    public long? MaxBytes { get; init; }                      // 流式写入时提前拒绝
    public bool Overwrite { get; init; } = true;
    public string? IfMatch { get; init; }                     // ETag 条件替换
    public string? IfNoneMatch { get; init; }                 // 仅创建
}

public static class BlobCodecs
{
    public const string None = "none";
    public const string GZip = "gzip";
    // 未来可加 "zstd" / "brotli"；以 IBlobStore.SupportedCodecs 为准。
}

public sealed record BlobInfo(
    BlobKey Key,
    string ContentHash,        // SHA-256（hex）
    string ETag,               // 内容/版本标识
    long Length,               // 未压缩字节数
    long StoredLength,         // 实际占用
    string Codec,
    int ChunkSize,
    string? ContentType,
    BlobClass Class,
    DateTimeOffset CreatedAt,
    DateTimeOffset ModifiedAt,
    IReadOnlyDictionary<string, string> Metadata);

public sealed record BlobOpenOptions
{
    public bool Pin { get; init; } = true;      // 读取期间防止被 GC
    public bool VerifyHash { get; init; }
}

public interface IBlobStore
{
    long MaxBlobBytes { get; }
    IReadOnlyCollection<string> SupportedCodecs { get; }

    ValueTask<BlobInfo> PutAsync(
        BlobKey key, ReadOnlyMemory<byte> content,
        BlobCreateOptions? options = null, CancellationToken ct = default);

    ValueTask<BlobInfo> PutAsync(
        BlobKey key, Stream content,
        BlobCreateOptions? options = null, CancellationToken ct = default);

    ValueTask<BlobInfo> PutAsync(
        BlobKey key, PipeReader content,
        BlobCreateOptions? options = null, CancellationToken ct = default);

    ValueTask<IBlobWriter> CreateAsync(
        BlobKey key, BlobCreateOptions? options = null, CancellationToken ct = default);

    ValueTask<IBlobReader> OpenReadAsync(
        BlobKey key, BlobOpenOptions? options = null, CancellationToken ct = default);

    ValueTask<BlobInfo?> GetInfoAsync(BlobKey key, CancellationToken ct = default);
    ValueTask<bool> ExistsAsync(BlobKey key, CancellationToken ct = default);
    ValueTask<bool> DeleteAsync(BlobKey key, CancellationToken ct = default);

    IAsyncEnumerable<BlobInfo> ListAsync(
        BlobKey? prefix = null, int pageSize = 128, CancellationToken ct = default);

    ValueTask<BlobUsage> GetUsageAsync(CancellationToken ct = default);

    ValueTask<IBlobTransaction> BeginTransactionAsync(CancellationToken ct = default);
}

public interface IBlobWriter : IAsyncDisposable
{
    long BytesWritten { get; }
    ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default);
    Stream AsStream();
    ValueTask<BlobInfo> CommitAsync(CancellationToken ct = default);
    ValueTask AbortAsync(CancellationToken ct = default);
}

public interface IBlobReader : IAsyncDisposable
{
    BlobInfo Info { get; }
    long Length { get; }
    ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken ct = default);
    Stream AsStream();                                        // 可 seek
    ValueTask<byte[]> ReadAllAsync(long maxBytes, CancellationToken ct = default);
}

public interface IBlobTransaction : IAsyncDisposable
{
    ValueTask<BlobInfo> PutAsync(BlobKey key, ReadOnlyMemory<byte> content, BlobCreateOptions? options = null, CancellationToken ct = default);
    ValueTask<BlobInfo> PutAsync(BlobKey key, Stream content, BlobCreateOptions? options = null, CancellationToken ct = default);
    ValueTask<bool> DeleteAsync(BlobKey key, CancellationToken ct = default);
    ValueTask CommitAsync(CancellationToken ct = default);
    ValueTask RollbackAsync(CancellationToken ct = default);
}

public sealed record BlobUsage(
    long Bytes,
    long StoredBytes,
    int Entries,
    long? QuotaBytes);
```

异常建议统一继承 `BlobStoreException`：

- `BlobNotFoundException`
- `BlobAlreadyExistsException`
- `BlobConflictException`（ETag 不匹配）
- `BlobQuotaExceededException`
- `BlobTooLargeException`
- `BlobCorruptException`
- `BlobKeyInvalidException`
- `BlobAccessDeniedException`

## 5. 关键语义

### 5.1 命名空间与 key

- 插件拿到的是绑定到 `plugin/{pluginId}` 的 `IBlobStore`；key 只能是相对路径。
- 宿主/核心使用 `core/{subsystem}`。
- key 规则：
  - UTF-8，长度 ≤ 512；
  - `/` 分隔，不允许以 `/` 开头/结尾、不允许 `.`/`..` 段；
  - 不区分大小写由实现决定，建议**区分**并在文档中说明；
  - 不允许控制字符。
- `ListAsync` 只列自己的 namespace；前缀匹配，按 key 排序。

### 5.2 条目、资产与去重

- `blob_entries(namespace, key)` → 当前 `asset_id`。
- `blob_assets(content_hash, length, codec, chunk_size, ref_count, state)`。
- `blob_chunks(asset_id, chunk_index, data)`。
- 内容按未压缩字节计算 SHA-256；相同内容只存一份资产。
- 替换 key：
  1. 写入/复用新资产；
  2. 在同一个事务里更新 entry；
  3. 旧资产 `ref_count--`，为 0 时进入 GC 队列。
- 去重是全局的，但不暴露其他 namespace 的 key；`ContentHash` 只对当前插件自己的 Blob 返回。

### 5.3 事务与可见性

- `BeginTransactionAsync` 内的写入在 `CommitAsync` 之前对其他人不可见。
- 事务内不保证“读到自己未提交的 key”；需要时由调用方自己保留流/缓冲。
- 单个 `PutAsync` 是隐式事务。
- 大 Blob 采用 **staging**：chunk 先写入并标记 `state=staging`，最后用一个短事务把资产置为 `ready`、切换 entry；崩溃后由 GC 删除 staging。
- 插件不要把“Blob 写入”和“插件自己的外部文件写入”假设为同一个原子操作；需要一致时，以 Blob 为唯一事实来源，或先写数据、最后写 manifest Blob。

### 5.4 读取与 pin

- `OpenReadAsync` 默认 pin 资产，`Dispose` 时释放；GC 不会删除仍被 pin 的资产。
- 跨进程场景下 pin 需要落库（lease + 过期时间）或依赖 SQLite 读事务；第一版可以假设单进程，文档注明。
- 范围读：`ReadAsync(offset, buffer)` 只解压包含该范围的 chunk；chunk 大小默认 1 MiB。
- `AsStream()` 返回可 seek 的适配器，方便现有 `Stream` API（例如 STL 解析器）。

### 5.5 生命周期与配额

- `Persistent`：随工程保存/导出；默认不自动驱逐。
- `Cache`：可被 LRU 驱逐；插件必须能接受“读取时不存在”。
- `Temp`：工程关闭/插件卸载时删除，不导出。
- 每个 namespace 有独立的配额（字节数、条目数、单 Blob 上限）；超限抛 `BlobQuotaExceededException`。
- `GetUsageAsync` 返回当前用量与配额，插件可在 UI 中展示。
- 全局缓存压力下，宿主可以按 `Cache` → `Temp` 的顺序驱逐；`Persistent` 不静默删除。

### 5.6 压缩与 chunk 大小（插件决定）

- **是否压缩、用什么 codec，由插件决定**；宿主不自动判断。`Codec` 默认 `none`，插件显式选择 `gzip` 等。
- 宿主只负责执行选定的 codec：逐 chunk 压缩，读取时透明解压。范围读只解压命中的 chunk。
- 插件已经自行压缩过的内容（例如 PNG/GLB/zip，或插件自己的压缩格式）应使用 `Codec=none`，避免二次压缩。
- `ChunkSize` 由插件在宿主允许的范围内选择：
  - 大文件、顺序读为主：较大的 chunk（例如 4 MiB）压缩率更好；
  - 随机读为主：较小的 chunk（例如 64–256 KiB）读放大更小；
  - `null` 使用宿主默认值（建议 1 MiB）。
- 1 MiB chunk 下，逐块 gzip 与整体 gzip 的差距通常在 1–2%；插件如果更在意压缩率，可以自己压缩后按 `none` 存储。
- codec/chunk size 作为资产属性存储，便于诊断和迁移。

### 5.7 大小与内存

- API 不要求把大 Blob 读入内存；`ReadAllAsync(maxBytes)` 有硬上限。
- 写入端按 chunk 流式处理，峰值内存约为一个 chunk + 调用方缓冲。
- 小于 8 KiB 的 Blob 可以选择内联到 entry/asset 行（实现优化），避免 chunk 表行开销；不作为契约。

## 6. 参考存储模型（实现细节，非 API 契约）

```sql
blob_assets(
  id INTEGER PRIMARY KEY,
  content_hash TEXT NOT NULL UNIQUE,
  length INTEGER NOT NULL,
  stored_length INTEGER NOT NULL,
  codec TEXT NOT NULL,
  chunk_size INTEGER NOT NULL,
  chunk_count INTEGER NOT NULL,
  ref_count INTEGER NOT NULL,
  state INTEGER NOT NULL,          -- staging / ready
  created_at TEXT NOT NULL
);

blob_chunks(
  asset_id INTEGER NOT NULL,
  chunk_index INTEGER NOT NULL,
  data BLOB NOT NULL,
  PRIMARY KEY(asset_id, chunk_index)
);

blob_entries(
  namespace TEXT NOT NULL,
  key TEXT NOT NULL,
  asset_id INTEGER NOT NULL,
  class INTEGER NOT NULL,
  content_type TEXT,
  metadata_json TEXT,
  etag TEXT NOT NULL,
  created_at TEXT NOT NULL,
  modified_at TEXT NOT NULL,
  PRIMARY KEY(namespace, key)
);

blob_usage(
  namespace TEXT PRIMARY KEY,
  bytes INTEGER NOT NULL,
  stored_bytes INTEGER NOT NULL,
  entries INTEGER NOT NULL,
  quota_bytes INTEGER
);
```

说明：

- 真实 schema 由存储层决定；插件不应依赖表名或列。
- 资产与 entry 分离是去重、原子替换、pin/GC 的基础。
- `blob_usage` 可以用计数器维护，也可以在事务里增量更新；避免每次扫描。
- staging 资产可以在启动/关闭时清理；也可以加 lease 表处理跨进程。

## 7. 插件集成

`IPluginServices` 目前通过 `GetService<T>()` 暴露可选能力；Blob 存储适合走这条路径：

```csharp
var blobs = services.GetService<IBlobStore>();
if (blobs is null)
{
    // 宿主不支持 Blob 存储，降级或禁用相关功能
    return;
}
```

宿主返回的实例绑定到调用插件的 namespace，插件无法构造其他 namespace 的 key。

插件场景示例：

- ONNX 模型缓存：`cache/onnx/<hash>.onnx`，`Class=Cache`。
- 导出/中间文件：`exports/<name>.stl`，`Class=Persistent`。
- 缩略图/预览：小 Blob，`Class=Cache`。
- 运行日志/转写：按日期分 key，`Class=Persistent` 或 `Cache`。
- 需要多文件一致：`BeginTransactionAsync`，先写数据，最后写 manifest。

宿主在插件卸载时可以：

- 删除该 namespace 的 `Temp`；
- 按策略保留或删除 `Cache`；
- 询问用户是否保留 `Persistent`（或随工程保留）。

## 8. 与核心资产的关系

- **体数据 / mask**：保留专用的块表（64³ block、稀疏、occupancy 查询），不强行套通用 Blob API。
- **3D mesh asset**：可以复用同一套 `blob_assets`/`blob_chunks` 底层，但保留 `mesh_assets` 的领域字段（布局、编码、bounds、two-sided）。见 `3D_MODEL_STORAGE.md`。
- **插件 Blob**：通用层。
- 三者共享压缩/chunk/去重/GC 的实现，但 API 分区，避免插件拿到核心块表的写权限。

## 9. 插件自有 SQLite 表（方向性，待设计）

Blob 原语只适合“不透明的字节”。如果插件需要**结构化数据、索引、关系查询**，更自然的方向是允许插件在工程库里拥有自己的表。这一节只记录方向和必须解决的问题，不定义最终 API；对象系统可以以后再建在这一层上。

### 9.1 可选路径

**A. 单库 + 表前缀 + authorizer（推荐方向，若要做）**

- 所有表仍在同一个 `.layeron` SQLite 文件里，保持单文件工程。
- 插件表使用稳定的前缀，例如 `p_<plugin-slug>_`；slug 由宿主生成（不能直接信任插件名）。
- 宿主维护 `plugin_tables(plugin_id, table_name, schema_version, created_at)` 注册表。
- 通过 `sqlite3_set_authorizer` 限制插件连接：
  - 只允许 SELECT/INSERT/UPDATE/DELETE/CREATE/DROP/ALTER 自己前缀的表/索引/视图/触发器；
  - 拒绝 ATTACH/DETACH、PRAGMA（或只允许安全白名单）、VACUUM、`load_extension`；
  - 拒绝直接读 `sqlite_master`，改为宿主提供“列出我的表”的元数据 API。
- 插件不直接拿 `SqliteConnection`；宿主提供 `IPluginDatabase`（执行、查询、事务、迁移），内部复用宿主连接和 authorizer。

**B. 每插件独立 attached 数据库文件**

- 隔离和配额最干净，但会把“单工程文件”变成“工程 + 一堆旁文件”；需要打包/解包，跨插件事务也做不了。
- 除非未来明确要“工程是目录”，否则不建议。

**C. 宿主中介的 schema/对象 API（对象系统）**

- 插件不写 DDL，只声明实体/字段/索引，宿主生成表并管理迁移。
- 这是更上层的“对象系统”，可以把 Blob、引用、查询、迁移都包进去；现在不设计。

### 9.2 必须解决的问题

- **迁移**：插件声明 schema 版本和迁移脚本；宿主在工程打开/插件升级时按顺序执行，记录在注册表。失败要能回滚/阻止打开。
- **卸载/重装**：卸载插件时删除其表（或先备份并询问用户）；重装后不能误读旧版本数据。
- **配额**：SQLite 没有按表归属的硬配额；`dbstat` 在 `winsqlite3` 上不一定可用。可行策略：
  - 大块/大文件强制走 Blob API（有配额）；插件表只放结构化小数据；
  - 软配额 + 工程总大小监控 + 用户提示；
  - 如果以后自建 SQLite（启用 `SQLITE_ENABLE_DBSTAT_VTAB`），可以按表统计页数，做更硬的配额。
- **事务**：插件 SQL 必须加入宿主的事务/写者模型，不能自己开连接；避免长事务阻塞 UI 或其他插件。
- **导出/备份**：插件表天然在主库里，随工程导出；要能识别并排除缓存类表（插件声明）。
- **命名与权限**：前缀、slug、大小写、保留字、标识符引用；禁止访问宿主表和其他插件表。
- **作者化（authorizer）实现**：`Microsoft.Data.Sqlite` 没有直接暴露 `sqlite3_set_authorizer`，但 `SQLitePCLRaw` 有；需要在存储层封装，且要覆盖所有 SQL 入口（包括参数化查询、DDL、触发器）。
- **跨进程**：插件若绕过 API 直接打开同一个 DB 文件，作者化和配额都会失效；因此不能把文件路径暴露给插件。

### 9.3 与 Blob 的配合

- 推荐模式：**先写 Blob，再把 key/hash 写进插件表**。表写入失败时 Blob 成为孤儿，由 GC 回收；替换时先写新 Blob，再更新表，旧 Blob 由 GC 回收。
- 如果确实需要“表行 + Blob”严格原子，后续可以设计一个统一的 `IStorageTransaction`（同时暴露 `Database` 和 `Blobs`），把两者纳入同一个 SQLite 事务。现在不急着定。
- Blob 适合：大文件、导出物、缓存、模型、日志；插件表适合：索引、关系、状态、查询条件。

## 10. 安全

- 命名空间隔离 + key 校验，禁止路径穿越。
- 配额限制单插件占用；单 Blob 上限。
- 内容不可执行；消费者自行校验格式。
- 不用于密码/密钥；敏感数据用 `SecureApiKeyStore`。
- 若未来需要静态加密，应在资产层增加加密 codec，而不是在插件 API 里做。
- 插件是进程内受信代码，但 API 仍应防止误操作和意外冲突。

## 11. 测试矩阵

- key 校验：非法字符、超长、`..`、空段。
- 边界大小：0、1、chunk-1、chunk、chunk+1、跨多个 chunk。
- 大 Blob：> 1 GB（合成数据，验证不整块读入）。
- 去重：相同内容多次写入、跨 namespace 去重、ref_count。
- 替换：ETag/If-Match、If-None-Match、并发替换。
- 事务：多 Blob 提交、回滚、崩溃后 staging 清理。
- pin：读取中删除/替换、GC 不误删。
- 配额：单 Blob、namespace 总量、条目数。
- 缓存驱逐：LRU、读取缺失。
- 导入/导出：Persistent 包含、Cache/Temp 排除。
- 损坏：hash 不匹配、截断 chunk。
- 并发：多读者 + 单写者。

## 12. 待定

- Blob 存储是核心服务（`IPluginServices.Blobs`）还是可选能力（`GetService<IBlobStore>()`）？当前倾向后者。
- 插件是否允许写 `Persistent`？还是默认只允许 `Cache/Temp`，持久化需宿主批准？
- 去重范围：全局（跨 namespace）还是每 namespace？当前倾向全局，但不暴露跨 namespace 的 key/hash。
- 配额默认值与用户可见性。
- 缓存驱逐是否需要通知插件（事件/回调）。
- 跨进程 pin/lease 策略。
- 是否提供内容寻址（content hash）给插件做共享/缓存；当前只读 `ContentHash`，不提供跨 namespace 链接。
- 静态加密、备份时是否清理 Cache。
- 是否支持版本历史/回收站。
- 小 Blob 内联阈值。
- chunk 大小固定 1 MiB 还是可配置。
- **插件自有表**：是否确定走“单库 + 前缀 + authorizer”；迁移脚本由插件提供还是宿主生成；表配额如何统计；是否允许插件之间显式共享表；对象系统是否建在这一层上。
- **表 + Blob 的原子性**：是否引入统一的 `IStorageTransaction`，还是坚持“先写 Blob，再写表，孤儿 GC”的模式。

## 13. 落地顺序

1. **契约**：`BlobKey`、`BlobInfo`、`IBlobStore`、`IBlobReader/IBlobWriter`、异常；先用内存/临时实现跑通插件调用。
2. **SQLite 实现**：entries/assets/chunks、逐块 gzip、事务、pin/refcount、GC。
3. **插件接入**：`GetService<IBlobStore>()`，namespace 绑定；一个真实场景（如 ONNX 缓存）验证。
4. **配额/驱逐/导入导出**：Cache/Temp、用量、清理策略。
5. **边界场景**：大 Blob、并发、崩溃恢复、损坏检测。
