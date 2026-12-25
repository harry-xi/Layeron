# SQLite 作为体数据 + Mask 存储的实验

把真实场景（`C:\Users\harry\Desktop\shen-png`）里的体数据和全部 mask 以**与现有格式相同的块状布局**放进同一个 SQLite 数据库，然后对比“全部读进内存”时的加载时间、体积和内存占用。

迁移到正式存储格式的方案见 [`design-notes/SQLITE_STORAGE_MIGRATION.md`](../../design-notes/SQLITE_STORAGE_MIGRATION.md)。

结论先行：

- **全量加载不慢**：体数据 0.67 s vs 现有格式 0.76 s；16 个 mask 合计 0.47 s vs 0.49 s。SQLite 甚至略快。
- **体积更小**：1909.7 MiB vs 原始文件合计 2017.2 MiB（0.95x），主要是 legacy `阈值` mask 在库里被重新压缩。
- **内存稳态基本一样**：两者最终都持有 2413 MiB 托管对象；SQLite 额外只有可控的 page cache（16–95 MiB），`PRAGMA shrink_memory` 后可释放。
- **只有随机块访问明显慢**（0.17 ms vs 0.04 ms / 256 KiB），全量加载场景不受影响。

## 数据

| 项目 | 值 |
|---|---|
| 体数据 | `volume.b3d`，1361×1361×901 uint8，1815.0 MiB（块补齐后文件 1.90 GB） |
| mask | 16 个 `.b3m`，合计 202.2 MiB（其中 legacy `阈值 [0, 51]` 占 182.4 MiB） |
| 块 | 64×64×64；体数据 7260 块 × 256 KiB；mask 位打包 32 KiB/块 |
| 机器 | Windows，32 GiB RAM，NVMe SSD；数据完全在 OS 文件缓存中（warm） |

## 存储方案

一个数据库、两张表，块布局与现有格式一致：

```sql
CREATE TABLE layers(
    id INTEGER PRIMARY KEY, name TEXT, kind INTEGER,          -- 0=volume, 1=mask
    dim_x, dim_y, dim_z, blocks_x, blocks_y, blocks_z,
    element_type, block_edge, compression,                     -- 0=raw, 1=gzip
    source_path, source_bytes, source_encoding
);

-- 64 KiB page，rowid 表 + 唯一索引
CREATE TABLE blocks(
    id INTEGER PRIMARY KEY,
    layer_id INTEGER NOT NULL,
    block_index INTEGER NOT NULL,
    state INTEGER NOT NULL,        -- 1=全 1，2=普通（空块不建行）
    payload BLOB NOT NULL,         -- 体数据：256 KiB 原始；mask：gzip 后的 32 KiB 位图
);
CREATE UNIQUE INDEX ix_blocks ON blocks(layer_id, block_index);
```

要点：

- 体数据块是原始 256 KiB；mask 块逐块 gzip（`CompressionLevel.Optimal`），空块直接不存行。
- **用 rowid 表 + 唯一索引，不用 `WITHOUT ROWID`**。后者把整个 payload 放进主键 B 树，256 KiB 大块的随机点查会慢 2–5 倍（见 `results/pretest-tune.txt`）。
- 64 KiB page 明显优于 4 KiB（随机 256 KiB 块：0.17 ms vs 0.26 ms）。
- 写入时 `journal_mode=OFF; synchronous=OFF; cache_size=-1048576`，一个 layer 一个事务。
- 运行时通过 `SQLitePCLRaw.provider.sqlite3` 直接使用 Windows 自带的 `winsqlite3.dll`（SQLite 3.53.4），不需要额外 native 包。

### Mask 的块顺序坑

体数据的块顺序是 **x 最快**（`bx + BX*(by + BY*bz)`），mask 的序列化顺序是 **z 最快**（`(bx*BY + by)*BZ + bz`）。两者不同，做坐标到块索引的映射时必须区分，否则随机体素查询会得到“看起来差不多但总数不对”的结果。

## 复现

```powershell
# 全流程（ratio + tune + build + bench，tune 会占用约 0.6 GiB 临时空间）
dotnet run -c Release --project experiments/sqlite-volume -- all `
    --data "C:\Users\harry\Desktop\shen-png" `
    --work "experiments/sqlite-volume/out"

# 正式流程（逐个独立进程，便于测内存）
dotnet run -c Release --project experiments/sqlite-volume -- build      --work .../out
dotnet run -c Release --project experiments/sqlite-volume -- mem-existing --work .../out
dotnet run -c Release --project experiments/sqlite-volume -- mem-sqlite --cache 16  --work .../out
dotnet run -c Release --project experiments/sqlite-volume -- mem-sqlite --cache 256 --work .../out
dotnet run -c Release --project experiments/sqlite-volume -- bench      --work .../out
```

`out/` 已被 `.gitignore` 忽略，里面是数据库和运行日志；`results/` 保存了正式运行的文本输出。

## 结果

### 建库

| 项目 | 值 |
|---|---|
| 时间 | 6.7 s（warm）～19.5 s（冷一些的预测试） |
| 行数 | 26 468（体数据 7260 + mask 19 208） |
| 逻辑 payload | 2410.3 MiB（体数据 1815.0 + mask 原始 595.3） |
| 数据库文件 | 1909.7 MiB，30 555 个 64 KiB page，0 free page |

### 全量加载进内存（正式运行两次，取中位数）

| 方式 | 时间 | 吞吐 | 说明 |
|---|---:|---:|---|
| 原始文件顺序读 | 0.36 s | ~5.0 GB/s | I/O 上限，不物化 |
| `Big3DArray.Load`（现有） | 0.76 s | 2.38 GB/s | 7260 个 256 KiB 数组 |
| SQLite → `byte[][]` | 0.67 s | 2.72 GB/s | 同样的块布局，`GetFieldValue<byte[]>` |
| SQLite → 复用缓冲 | 1.38 s | 1.31 GB/s | 只读不物化，反而更慢 |

> 这张表里 SQLite 的“全量物化”比现有 loader 快约 13%。原因是 `GetFieldValue<byte[]>` 直接为每个块分配目标数组并拷贝；而 `GetBytes` 到复用缓冲在这个 build 上反而多了一次内部处理。**结论：全量加载时按块 `GetFieldValue<byte[]>` 是最优路径。**

### 16 个 mask 全量加载成 `Big3DBitMap`

| | 现有 `.b3m` | SQLite | 比值 |
|---|---:|---:|---:|
| 总时间（两次运行） | 0.47–0.49 s | 0.44–0.47 s | 0.95x |
| 最大单块 mask `Temp1` | 142–159 ms | 122–125 ms | 0.77–0.88x |
| `阈值 [0, 51]`（legacy raw） | 105–113 ms | 115–146 ms | 1.09–1.30x |

小 mask 的绝对值只有几毫秒，单次波动较大；总量上两者基本持平，SQLite 略快。逐块 gzip 的解压开销被“只读 27.8 MiB 压缩数据”抵消了。

### 体积

| | MiB |
|---|---:|
| SQLite 文件 | 1909.7 |
| 原始文件合计 | 2017.2 |
| 比值 | **0.95x** |

mask 的逐块 gzip 总体只比整文件 gzip 大 1–2%：例如 `Temp1` 8220 KiB vs 8032 KiB；非 legacy mask 在库里合计 20.1 MiB，对应文件 19.9 MiB。体积收益来自把 182 MiB 的 legacy `阈值` mask 重新压缩到 7.7 MiB。

### 内存（全部加载进内存之后，独立进程 + 强制 GC）

| 状态 | 托管内存 | private | 备注 |
|---|---:|---:|---|
| 现有：体数据 | 1815 MiB | 1856 MiB | |
| 现有：体数据 + 16 mask | 2413 MiB | 2628 MiB | |
| SQLite cache 16 MiB | 2413 MiB | 2530 MiB | pager 16 MiB |
| SQLite cache 256 MiB | 2413 MiB | 2626 MiB | pager 实际 95 MiB |
| SQLite cache 1024 MiB | 2413 MiB | 2617 MiB | pager 实际 95 MiB（请求 1 GiB 未用满） |
| SQLite，`shrink_memory` 后 | 2413 MiB | 2516–2532 MiB | pager 0 |
| SQLite，关闭连接后 | 2413 MiB | 2517–2532 MiB | 与现有格式同量级 |

**托管内存完全相同**（2413 MiB），因为 SQLite 路径是直接把行读进目标数组，没有额外的全量副本。SQLite 的额外成本只有 page cache：

- 16 MiB cache：额外约 16 MiB；加载全量数据仍只要 1.4 s。
- 256 MiB / 1 GiB 请求：实际 pager 只到约 95 MiB。
- `PRAGMA shrink_memory` 可以把 page cache 立即还给系统，连接保持打开。

### 随机访问：内存 vs 文件 vs SQLite

前面那张表只比了“文件 pread”和“SQLite”，没有把**内存**放进来。补测（当前数据全部在内存中的真实路径）：

| 操作 | 内存 | 文件 pread | SQLite 块表 |
|---|---:|---:|---:|
| 随机体素读（体数据） | **32 ns** | – | 需要先取 256 KiB 块，约 100–600 µs |
| 随机 256 KiB 块（读取整块） | **23 µs**（10.9 GB/s） | 40 µs | 174 µs |
| 随机体素读（mask） | **32 ns** | – | 需要先取 32 KiB 块 + gunzip，约 100–400 µs |
| 随机 32 KiB mask 块（复制） | **1.4 µs** | – | 约 100–400 µs |

两个不同的量级要分开看：

- **单个体素**：内存是 ~30 ns；SQLite 要先定位并读出整个块，代价是 10⁴–10⁵ 倍。这是“存储格式 vs 内存”的差距，任何磁盘格式都赢不了。
- **整块（256 KiB）**：内存 ~23 µs，SQLite ~174 µs，差约 7.6 倍；文件 pread ~40 µs。这个差距才是“块表本身”的寻址开销。

关键点是：**如果设计目标就是全量加载进内存，那么加载完成之后随机访问根本不经过 SQLite**，两者是同一份 `Big3DArray` / `Big3DBitMap`，随机访问性能完全一样。SQLite 只在加载/保存时出现，而在加载这个维度上它已经和现有格式打平。

作为参考，随机 z 切片（484 个块 = 126 MiB）文件是 25–26 ms/片，SQLite 块表 91–93 ms/片。只有当应用真的按块流式读取时才需要关心这一行。若以后需要这种模式，可以把体数据改成“单行大 BLOB + `sqlite3_blob_read`”：128 MiB 子集上顺序 4.9 GB/s、随机 256 KiB 0.037 ms，基本等于原生文件（见 `results/pretest-tune.txt`）。注意默认 `SQLITE_MAX_LENGTH` 约 1 GB，整卷 1.9 GB 的单 BLOB 需要确认编译上限，块表没有这个问题。

## 结论

1. **在“全量读进内存”的目标下，SQLite 块表是一个可行甚至略有优势的方案**：加载时间持平或更快，体积小 5%，托管内存完全一致。
2. **额外内存可控**：连接打开时多 16–95 MiB page cache；用 16 MiB cache 或 `shrink_memory` 可以进一步压低。不存在“SQLite 会多占一份数据”的问题。
3. **随机访问不是 SQLite 的竞争维度**：内存单次体素 ~32 ns，SQLite 需要先取块（~0.1–0.6 ms），差 4–5 个数量级；整块比较也是内存 23 µs vs SQLite 174 µs。既然数据最终都在内存里，这个差距只在“流式读盘”或“增量保存”时才会被感知。
4. **值得保留的细节**：rowid+索引、64 KiB page、mask 逐块 gzip、体数据/ mask 的块顺序不同。

## 能不能替代现有的分立文件？

**可以，而且以现在的使用方式（全量加载 + 大量稀疏 mask）看是个不错的选择。** 它带来的实际好处：

- **单文件工程**：体数据、所有 mask 的名称/颜色/可见性、尺寸元数据都在一个 `.layeron` 里，分享/备份/版本化都简单。
- **保存变成增量**：现在保存一个 mask 要重写整个 `.b3m`（`Temp1` 是 190 MB 原始 / 8 MB gzip）；SQLite 里改几个 64³ 块只需要更新对应 BLOB 和索引页，WAL 下几十毫秒级。对“画几笔就保存”的工作流是实质性提升。
- **稀疏 mask 天然合适**：空块不建行，`阈值` 这种 182 MiB 的 legacy 文件在库里只有 7.7 MiB。
- **事务/崩溃一致性**：一次保存是一个事务；`journal_mode=WAL` + `synchronous=NORMAL` 比“写到一半断电留下半个文件”稳。
- **加载/体积/内存三项都不输**：见上面的数据。

代价和需要注意的点：

- **原生依赖**：目前是零依赖自定义格式；用 SQLite 要么依赖 `winsqlite3.dll`（Windows），要么带 `e_sqlite3`（跨平台）。可接受，但确实多一个 native 依赖。
- **随机访问变慢**：块表点查约 4 倍慢于 pread。只影响流式/增量路径，不影响全量加载。
- **不要用 `WITHOUT ROWID` 存大 BLOB**：实测慢 2–5 倍；用 rowid + 唯一索引。
- **page size 必须建库时定**：64 KiB；已有小 page 库要 `VACUUM` 才能改。
- **实际保存不能用 `journal_mode=OFF`**：那是建库/导入用的；运行时用 WAL + `synchronous=NORMAL` + `busy_timeout`。
- **删除 mask 会留下 free page**：需要 `auto_vacuum=INCREMENTAL` 或偶尔 `VACUUM`。
- **单 BLOB 有 1 GB 默认上限**：整卷 1.9 GB 不能作为一个 BLOB（除非改编译上限）；块表没有这个问题。
- **多实例并发**：SQLite 是单写者；WAL 允许并发读。现有分立文件同样有多实例冲突，但语义要重新定义（建议一个工程一个连接/一个写者）。
- **格式版本**：用 `PRAGMA user_version` 或 `meta` 表存 schema 版本，迁移逻辑要提前想好。

如果决定走这条路，建议的最小 schema 就是本实验里的 `layers` + `blocks`，再加一张 `meta(key,value)`；运行时 `PRAGMA journal_mode=WAL; synchronous=NORMAL; foreign_keys=ON; busy_timeout=5000; cache_size=-16384`。块索引里显式存一个 `block_order`（体数据 x-fastest / mask z-fastest），不要靠隐式约定。

## 文件

| 路径 | 内容 |
|---|---|
| `Program.cs` | 建库、加载、bench、内存、压缩率、tuning 的全部代码 |
| `results/` | 正式运行的原始输出（建库、内存、bench ×2、内存随机访问基线） |
| `out/` | 运行产物（数据库、日志），已 gitignore；实验后可删除 |

## 测量口径

- 全部数据在 OS 文件缓存中（32 GiB RAM，数据 1.9 GiB），衡量的是**热缓存**下的加载与处理成本，不含冷盘 I/O。
- 每个加载项至少跑 1 次预热 + 2 次计时，取中位数；表里给出 min/中位/max。
- 内存随机访问是加载完成后的基线：体素 32 ns 是 `Big3DArray`/`Big3DBitMap` 索引器的实际成本（含坐标换算和边界检查），不是纯内存延迟。
- SQLite 3.53.4（Windows `winsqlite3.dll`），64 KiB page，rowid 表 + 唯一索引。
- 正式流程按“建库 → 内存测量（独立进程）→ 加载/性能”顺序在前台单进程序列执行，总耗时约 33 s；内存随机访问基线单独运行（`mem-random`，约 3 s）。
