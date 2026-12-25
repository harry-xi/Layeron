# 存储迁移：`.b3d` / `.b3m` → SQLite 工程库

> 状态：计划（配合 Layeron 存储重构）
> 依据：`experiments/sqlite-volume/` 的实验结果（`README.md` 与 `results/`）
> 目标：把“体数据 + 多个 mask + 元数据”从分立文件迁移到一个 SQLite 工程文件，并保留旧格式的导入/导出能力。
> 3D 模型的独立存储设计见 `design-notes/3D_MODEL_STORAGE.md`。

## 1. 目标与非目标

**目标**

- 一个工程一个文件（建议扩展名 `.layeron`），包含体数据、全部 mask 及其名称/颜色/可见性、尺寸和格式元数据。
- 迁移工具能读取现有 `.b3d` / `.b3m`，生成等价的 SQLite 库，并做逐块校验。
- 运行时的加载结果与现在相同：`ReadonlyBig3DArray` / `Big3DBitMap` 全量进内存。
- 保存支持按脏块增量写入，而不是重写整个 mask。
- 保留 `.b3d` / `.b3m` 的导出能力，作为交换格式和回退路径。

**非目标（至少第一阶段）**

- 不做流式渲染（数据仍然全量进内存）。
- 不改变现有 `Big3DArray` / `Big3DBitMap` 的内存布局。
- 不引入网络存储、多写者并发。

## 2. 现有格式（迁移必须精确匹配）

### 2.1 体数据 `.b3d`

```
offset 0    int32   magic = 0x3244334C   // ASCII "L3D2" little-endian
offset 4    int32   version = 2
offset 8    uint8   elementType          // 0 = byte, 1 = ushort
offset 9    int32   X, Y, Z
offset 21   int32   BlocksX, BlocksY, BlocksZ
offset 33   blocks...
```

- 整个流可能是 gzip（前两字节 `1F 8B`）；加载器会自动识别。
- 块按 `blockIndex = bx + BlocksX * (by + BlocksY * bz)` 顺序写出（**x 最快**）。
- 每块固定 64³ 个元素，块内 `localIndex = lz*64*64 + ly*64 + lx`。
- 尺寸不是 64 的倍数时，边缘块仍然完整存储，含 padding；迁移时原样保留。
- 元素大小：byte = 262 144 B/块，ushort = 524 288 B/块。

参考实现：`Layeron.Big3DArray/VolumeIO.cs`、`Big3DArray.cs`、`Big3DArrayFactory.cs`。

### 2.2 Mask `.b3m`

```
BinaryWriter.Write(string Name)   // 7-bit 长度前缀 + UTF-8
4 bytes  RGBA                    // 顺序是 R,G,B,A（alpha 即 overlay 不透明度）
1 byte   visible (bool)
然后二选一：
  "B3MC" + gzip(body)             // 当前格式
  body                            // legacy，未压缩
```

`body`：

```
int32 X, Y, Z
for each block（blockIndex = (bx*BlocksY + by)*BlocksZ + bz，z 最快）:
    uint8 state        // 0 = 全空，1 = 全 1，2 = 普通
    if state == 2:
        32768 bytes    // 1 bit/voxel，LSB-first
                       // bitIndex = (lz << 12) | (ly << 6) | lx
```

- **mask 的块顺序是 z 最快，与体数据相反**。迁移和坐标映射必须区分。
- 文件名不一定等于层名；以 header 里的 `Name` 为准（实验数据里就有内部名与文件名不同的情况）。
- 允许重名（实验数据里有两个 `mask4_clean_r5_closed`）；数据库里用自增 id 区分，`name` 只作显示。
- 边缘块 padding 位原样保留，加载器不会清理；迁移也不应擅自改写。
- legacy `.b3m`（无 `B3MC`）也必须支持，例如实验数据里的 `阈值 [0, 51].b3m`。

参考实现：`Layeron.App/Models/MaskLayer.cs`、`Layeron.Big3DArray/Big3DBitMap.cs`。

## 3. 目标 schema

```sql
PRAGMA page_size = 65536;          -- 必须在第一次写之前
PRAGMA auto_vacuum = INCREMENTAL;  -- 也必须在建表前
PRAGMA user_version = 1;

CREATE TABLE meta(
    key   TEXT PRIMARY KEY,
    value TEXT NOT NULL
);

CREATE TABLE layers(
    id           INTEGER PRIMARY KEY,
    kind         INTEGER NOT NULL,              -- 0 = volume, 1 = mask
    name         TEXT    NOT NULL,              -- 显示名（mask 来自 header）
    dim_x        INTEGER NOT NULL,
    dim_y        INTEGER NOT NULL,
    dim_z        INTEGER NOT NULL,
    blocks_x     INTEGER NOT NULL,
    blocks_y     INTEGER NOT NULL,
    blocks_z     INTEGER NOT NULL,
    block_edge   INTEGER NOT NULL,              -- 64
    element_type INTEGER,                       -- volume: 0/1；mask: NULL
    block_order  INTEGER NOT NULL,              -- 0 = x-fastest, 1 = z-fastest
    compression  INTEGER NOT NULL,              -- 0 = raw, 1 = gzip(per block)
    color_argb   INTEGER,                       -- mask
    visible      INTEGER,                       -- mask
    source_path  TEXT,                          -- 迁移来源，便于审计
    source_bytes INTEGER,
    source_mtime TEXT,
    source_hash  TEXT                           -- 可选：源文件 SHA-256
);

CREATE TABLE blocks(
    id          INTEGER PRIMARY KEY,
    layer_id    INTEGER NOT NULL REFERENCES layers(id) ON DELETE CASCADE,
    block_index INTEGER NOT NULL,
    state       INTEGER NOT NULL,               -- 1 = 全 1, 2 = 普通；全空不建行
    payload     BLOB    NOT NULL,               -- volume: 原始块；mask: gzip 位图
    UNIQUE(layer_id, block_index)
);
```

设计约束（来自实验）：

- **rowid 表 + 唯一索引，不用 `WITHOUT ROWID`**。大 BLOB 放进主键 B 树会让点查慢 2–5 倍。
- **64 KiB page**：256 KiB 块正好约 4 页，随机块读取比 4 KiB page 快很多。
- 体数据块保持原始字节（不压缩）；mask 逐块 gzip。实验测得逐块 gzip 只比整文件 gzip 大 1–2%。
- 空块省略行；全 1 块用 `state=1` + 空 payload 表示。
- `block_order` 显式存，禁止依赖“体数据和 mask 都是同一种顺序”的假设。
- 可选：给 `blocks` 加 `payload_bytes`/`crc32`，用于校验和断点续传；不急于第一版。

## 4. 迁移流程

建议做成独立 CLI（或 App 内的“导入旧工程”），输入目录 + 输出 `.layeron`。

### 4.1 发现与预检

1. 定位体数据（默认 `volume.b3d`，或显式参数）。
2. 解析体数据 header；确定维度、块数、元素类型。
3. 枚举 `.b3m`（可递归），解析 header：名称、RGBA、可见性、维度、body 编码。
4. 校验 mask 维度 == 体数据维度。不匹配时默认拒绝并报出文件名；不要静默缩放。
5. 输出迁移计划：层数、每层块数、预计体积、目标路径。

### 4.2 建库

- 目标文件先写到 `xxx.layeron.tmp`；成功后原子重命名，避免半成品。
- 建库阶段使用：
  ```sql
  PRAGMA journal_mode = OFF;
  PRAGMA synchronous = OFF;
  PRAGMA locking_mode = EXCLUSIVE;
  PRAGMA cache_size = -1048576;
  PRAGMA temp_store = MEMORY;
  ```
- 每个层一个事务；体数据按块顺序流式写入，mask 逐块解析后写入。
- mask 的 state=2 块：读 32 KiB → gzip → 插入；state=1 → 空 payload；state=0 → 跳过。
- 完成后切换运行时 pragma：
  ```sql
  PRAGMA journal_mode = WAL;
  PRAGMA synchronous = NORMAL;
  PRAGMA foreign_keys = ON;
  PRAGMA busy_timeout = 5000;
  PRAGMA cache_size = -16384;      -- 16 MiB 足够；实验里 16 MiB 不影响全量加载
  ```
- 写入 `meta`：`format_version`、`created_at`、`source_dir`、`app_version`。

### 4.3 校验（迁移必须做）

按强度从低到高：

1. **计数**：每层行数 == 源文件非空块数（mask），体数据行数 == BlocksX*BlocksY*BlocksZ。
2. **逐块内容**：
   - 体数据：重新读取 `.b3d` 的每个块，与 DB 的 `payload` 做字节比较（或分块哈希）。
   - mask：DB 的 gzip payload 解压后与源文件对应块比较。
3. **随机体素抽样**：用现有加载器把源文件加载成 `Big3DArray`/`Big3DBitMap`，从 DB 加载成同样的对象，随机抽 1–10 万个体素比较（实验里就是靠这个发现块顺序 bug 的）。
4. **全量哈希**：对体数据块和 mask 解压块做流式哈希，记录到 `meta`；之后可用于“库是否被意外修改”的检查。

任一步失败：报告具体层/块/体素，删除 tmp 文件，不覆盖已有输出。

### 4.4 幂等与回滚

- 默认拒绝覆盖已存在的输出；`--force` 才覆盖。
- 保留源文件不动；迁移成功后给用户一份“可以删除/归档源文件”的提示，而不是自动删除。
- 迁移日志写入 `meta` 或单独的 `.migration.log`。

## 5. 运行时读写设计

### 5.1 打开工程

```
Data Source=project.layeron;Mode=ReadWrite;Cache=Private;Pooling=false
PRAGMA journal_mode=WAL;
PRAGMA synchronous=NORMAL;
PRAGMA foreign_keys=ON;
PRAGMA busy_timeout=5000;
PRAGMA cache_size=-16384;
```

- 加载体数据：`SELECT payload FROM blocks WHERE layer_id=? ORDER BY block_index`，逐行 `GetFieldValue<byte[]>` 直接得到目标块数组。实验里这条路径比现有 `Big3DArray.Load` 略快。
- 加载 mask：按 `block_index` 升序读 `(state,payload)`，解 gzip 后 `SetBlockPacked`；全 1 块填 `ulong.MaxValue`。实验里 16 个 mask 总耗时与现有格式持平。

### 5.2 增量保存

- 在内存里维护每层的 dirty block 集合（编辑操作天然知道改了哪些块）。
- 一次保存 = 一个事务；对每个 dirty block：
  - 体数据：`INSERT ... ON CONFLICT(layer_id,block_index) DO UPDATE SET payload=excluded.payload`。
  - mask：
    - 全空 → `DELETE FROM blocks WHERE layer_id=? AND block_index=?`
    - 全 1 → upsert `state=1, payload=x''`
    - 普通 → 打包 32 KiB、gzip、upsert `state=2`
- 只提交脏块。不要整层重写；这是相对现有 `.b3m` 整文件保存的主要收益。
- 删除 mask 层后，空出的页由 `auto_vacuum=INCREMENTAL` + 定期 `PRAGMA incremental_vacuum` 回收。
- 定期 `PRAGMA wal_checkpoint(TRUNCATE)`，避免 WAL 无限增长；设置 `journal_size_limit`。

### 5.3 并发

- SQLite 单写者。建议一个工程一个写连接（UI 线程或专门的存储线程），读可以多连接。
- WAL 下允许“多读 + 单写”；跨进程同时编辑同一工程仍然要避免（加一个应用级 `project.lock` 或依赖 `busy_timeout` 报错提示）。
- 不要把工程放在网络盘上（SQLite 的文件锁语义不可靠）。

## 6. 兼容与上线步骤

1. **阶段 A：只读导入**
   - 新增“导入旧工程”功能，生成 `.layeron`，旧格式完全不动。
   - 用实验里的校验流程保证等价。
2. **阶段 B：双读**
   - 打开目录时：有 `.layeron` 就用它；否则提示导入 `.b3d/.b3m`。
   - 保留 `.b3d/.b3m` 导出（至少 mask 导出），方便回退和与旧版本交换。
3. **阶段 C：默认 SQLite**
   - 新建工程默认 `.layeron`；旧格式仅作为导入来源。
   - 观察一段时间后再决定是否移除导出。

迁移工具的输出信息建议包含：

```
volume: 7260 blocks, 1815.0 MiB, 1.9s
mask 1/16: Mask 1, 60 blocks, 0.05 MiB
...
database: 1909.7 MiB, 26468 rows, 6.7s
verify: 26468/26468 blocks OK, 100000 voxels OK
```

## 7. 实验依据（为什么这样选）

来自 `experiments/sqlite-volume/README.md`：

- 全量加载：体数据 0.67 s vs 现有 0.76 s；16 个 mask 0.44–0.47 s vs 0.47–0.49 s。
- 体积：1909.7 MiB vs 原始文件 2017.2 MiB（0.95x）。
- 托管内存：两者都是 2413 MiB；SQLite 只多 16–95 MiB page cache，`shrink_memory` 可释放。
- 随机访问（仅流式场景相关）：单块 174 µs vs 文件 40 µs vs 内存 23 µs；单个体素内存 ~32 ns。
- 逐块 gzip 相对整文件 gzip 只大 1–2%。
- `WITHOUT ROWID` 存大 BLOB 明显更慢；64 KiB page、rowid + 唯一索引是实测最优组合。
- 单行大 BLOB + `sqlite3_blob_read` 可以做到接近原生文件速度，但默认 1 GB 的 `SQLITE_MAX_LENGTH` 装不下 1.9 GB 整卷；块表没有这个限制。

## 8. 风险与待定项

| 风险 / 决策 | 说明 | 建议 |
|---|---|---|
| native 依赖 | 现在零依赖；SQLite 需要 `winsqlite3.dll` 或 `e_sqlite3` | Windows 可先用系统 `winsqlite3.dll`；跨平台用 `SQLitePCLRaw.bundle_e_sqlite3` |
| 单写者 | 多实例同时编辑同一工程会冲突 | 应用级锁 + `busy_timeout`；明确“一个工程一个写者” |
| 1 GB BLOB 上限 | 整卷不能单 BLOB | 体数据用块表；不要走单 BLOB 路线 |
| 删除层产生 free page | 数据库不会自动缩小 | `auto_vacuum=INCREMENTAL` + 定期 `incremental_vacuum` |
| 压缩策略 | 逐块 gzip 有流头开销，但实测只差 1–2% | 第一版沿用 gzip；未来可评估 zstd |
| mask 维度不一致 | 现有数据都匹配，未来可能不匹配 | 迁移时严格校验；schema 已按层存维度，未来可支持 |
| 重名 mask | 文件名与层名不同，层名可重复 | 用 id 标识，name 仅显示 |
| 格式版本 | 未来 schema 变化 | `PRAGMA user_version` + `meta.format_version`，写迁移函数 |
| 校验成本 | 全量逐块校验要再读一遍数据 | 迁移时做；日常打开不做，只在 `integrity_check` 或手动时做 |
| 工程备份 | 单文件损坏影响全部 | 提供“导出旧格式”/备份副本；SQLite 本身有 WAL 恢复能力 |

## 9. 可复用的实验代码

`experiments/sqlite-volume/Program.cs` 里已经有一份可运行的参考实现：

- `ReadVolumeFile` / `ReadMaskFile`：解析两种旧格式的 header。
- `InsertVolume` / `InsertMask`：流式写入块表，mask 逐块 gzip。
- `ReadVolumeBlocks` / `ReadMaskBitmap`：从 DB 全量加载成现有内存类型。
- `BlockIndex`：体数据 x-fastest / mask z-fastest 的坐标映射。
- `BuildDatabase`：schema、pragma、事务边界。

重构时建议把它拆成两个正式项目：

- `Layeron.Storage.Sqlite`：schema、打开/加载/增量保存、pragma、迁移 schema 版本。
- `Layeron.Migrate`（或 App 内的导入服务）：旧格式发现、导入、逐块校验、日志。

已知需要补的部分：任意输入路径/批量工程、层颜色与可见性写入、`block_order`/`source_hash` 字段、失败回滚、进度输出、单元测试（用小尺寸合成卷覆盖边缘块、ushort、legacy mask、gzip 体数据）。
