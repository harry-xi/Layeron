# 新数据集 `D:\shen-2\out_crop`：SQLite 存储测量报告

> 对应原始日志：本目录下的 `01-build.txt` ～ `11-verify.txt`。
> 测量顺序：阶段 1 → 2 → 5 → 6 → 4；阶段 3（逐步增量保存/WAL 细项）按要求未执行。
> 所有运行启用了前台近似调度：`priority: High, thread=Highest, timer=1ms, ecoqos=off`。
> 所有数据均在 OS 文件缓存中（warm）；测试数据库测完后已删除。

## 0. 数据概况

| 项目 | 结果 |
|---|---|
| 体数据 | 1273×1273×1037，**UInt16**，6800 个 64³ block |
| 体数据块大小 | **512 KiB/block**（16-bit），非旧数据的 256 KiB |
| 体数据 payload | 3400.0 MiB（文件 3400 MiB） |
| mask | 14 个，文件合计 8.9 MiB |
| mask 块网格 | 20×20×17 = 6800 blocks/mask |
| mixed blocks 合计 | 7526 个，解码后约 **235.19 MiB** |
| 最大 mask | `阈值 [22639, 28597]`：1945 mixed，约 60.8 MiB |
| 第二大 mask | `阈值 [0, 23433]`：1767 mixed，约 55.2 MiB |

新 `.b3m` 文件在 `B3MC` 前带有 name / RGBA / visible 前缀；测量程序已按此解析。

---

## 1. 建库与全量加载

### 1.1 建库

| 项目 | 结果 |
|---|---:|
| 首次建库 | 11.5 s |
| 重建一次（较冷） | 27.7 s |
| 行数 | 14,380 |
| 逻辑 payload | 3635.2 MiB |
| DB 文件 | **3470.8 MiB** |
| 原始文件合计 | 3408.9 MiB |
| 比值 | **1.02x** |
| page | 55,533 × 64 KiB，0 free |

说明：volume payload 3400 MiB，mask 压缩后实际 BLOB 合计约 9.2 MiB；DB 比“volume + mask 压缩数据”多约 61 MiB，主要是页面/索引/64 KiB page 布局开销，而不是 mask 数据本身。

### 1.2 体数据全量加载

| 路径 | 时间（中位数） | 吞吐 |
|---|---:|---:|
| 原始文件顺序读 | 676 ms | 5029 MiB/s |
| `Big3DArray.Load`（现有） | **1431 ms** | 2376 MiB/s |
| SQLite → `byte[][]` | **866 ms** | 3926 MiB/s |
| SQLite → 复用缓冲 | 2229 ms | 1526 MiB/s |

SQLite 全量物化比现有 loader 快约 **1.65x**；复用缓冲仍然更慢。现有一次调用的 min/med/max：Big3DArray `882/1431/1431 ms`，SQLite `852/866/866 ms`。

### 1.3 14 个 mask 全量加载成 `Big3DBitMap`

| | 现有 `.b3m` | SQLite | 比值 |
|---|---:|---:|---:|
| 总时间 | 246 ms | **224 ms** | 0.91x |
| `阈值 [0, 23433]`（1793 行） | 49 ms | 61 ms | 1.25x |
| `阈值 [22639, 28597]`（1945 行） | 52 ms | **43 ms** | 0.82x |
| 其余小 mask | 1–20 ms | 0–18 ms | 噪声较大 |

mask 总时间基本持平，SQLite 略快；最大两个 mask 都是 40–60 ms 量级。

### 1.4 随机块与随机切片

| 操作 | 文件 | SQLite | 差异 |
|---|---:|---:|---:|
| 随机 512 KiB block mean | 0.070 ms | 0.283 ms | 约 4x 慢 |
| 同上 p50 | 0.070 ms | 0.205 ms | |
| 同上 p99 | 0.127 ms | 1.669 ms | 约 13x 慢 |
| 随机 Z 切片（400 blocks = 200 MiB） | 34 ms/slice | 127 ms/slice | 约 3.7x 慢 |

### 1.5 页面/表结构调参（512 block = 256 MiB 子集）

| 变体 | scan ms | rand ms | p99 ms |
|---|---:|---:|---:|
| page 4K，WITHOUT ROWID | 274 | 1.855 | 2.473 |
| page 16K，WITHOUT ROWID | 210 | 1.039 | 6.642 |
| page 64K，WITHOUT ROWID | 170 | 0.843 | 6.125 |
| page 4K，rowid + index | 214 | 0.384 | 3.361 |
| **page 64K，rowid + index** | **152** | **0.288** | 4.581 |

- 仍然是 64 KiB page + rowid + 唯一索引最好；WITHOUT ROWID 明显更差。
- mmap 对均值略好（0.270 → 0.228–0.230 ms），但 p99 变差（2.7 → 3.9 ms），不采用。
- 单 BLOB 变体（256 MiB 子集）：文件 pread 49 ms / 5202 MiB/s，随机 0.068 ms；SQLite 单 BLOB 47 ms / 5443 MiB/s，随机 0.067 ms；基本等于原生文件。

### 1.6 内存（独立进程 + 强制 GC）

| 状态 | managed | private | working set | pager |
|---|---:|---:|---:|---:|
| 现有：volume | 3400 | 3458 | 3462 | – |
| 现有：volume + 14 mask | **3637** | 3741 | 3738 | – |
| SQLite cache 16 MiB | **3637** | 3752 | 3750 | 16 |
| 16 MiB + `shrink_memory` | 3637 | 3738 | 3734 | 0 |
| SQLite 16 MiB，关闭连接 | 3637 | 3737 | 3733 | – |
| SQLite cache 256 MiB | **3637** | 3790 | 3789 | 71 |
| SQLite 256 MiB，`shrink_memory` 后 | 3637 | 3721 | 3719 | 0 |
| SQLite 请求 1024 MiB | **3637** | 3816 | 3815 | 71（未用满） |
| SQLite 1024 MiB，`shrink_memory` 后 | 3637 | 3753 | 3748 | 0 |

- 加载时间：16 MiB cache 下 1.4 s（独立运行）。
- 托管内存完全一致：**3637 MiB**。
- SQLite 只多 page cache：16 MiB 配置为 16 MiB；256 MiB / 1 GiB 请求实际 pager 只到约 71 MiB。
- `PRAGMA shrink_memory` 可立即把 pager 还回去（0）。

---

## 2. 50 ms 切片预算

### 2.1 内存切片（warm）

| 切片 | p50 | p95 | p99 |
|---|---:|---:|---:|
| 内存 volume XY (z) | 1.70 ms | 1.80 | 1.80 |
| 内存 volume XZ (y) | 3.07 ms | 3.34 | 3.34 |
| 内存 volume YZ (x) | 7.72 ms | 8.22 | 8.22 |
| 内存 mask（14 个） | 0.0–0.6 ms | 最坏 6.0 ms（`parta` XZ） | — |

所有内存切片都远低于 50 ms。

### 2.2 SQLite 冷 mask XY 切片（只取相交块，cache 16 MiB）

| 项目 | 结果 |
|---|---:|
| 全部 14 个 mask 的 XY 切片 | **3.5–6.1 ms**（p50/p95/p99） |
| 最大 mask 全量加载 | 48.9 ms |
| 第二大 mask 全量加载 | 39.6 ms |
| 最小 mask 全量加载 | 0.2–3.3 ms |

观察：

- 单次 DB-backed mask 切片在这个新数据上也能满足 50 ms，因为大部分 block 为空，真正要 gunzip 的 mixed block 很少。
- 但加入实际切片渲染步骤后，DB 直读的净收益有限，而且会让渲染路径依赖 DB/page cache；在用 mask 保持全量内存更简单、更可预测。
- DB-backed **volume** Z 切片是 127 ms/slice，超过 50 ms；volume 必须常驻内存。

---

## 3. 长会话混合负载

连接配置：`journal=wal`、`synchronous=NORMAL`、`cache=-32768`（32 MiB）、`wal_autocheckpoint=1000`、`auto_vacuum=0`。
以下主要取重复运行（`07-session-repeat.txt`）；首次运行见方差说明。

### 3.1 一次性 volume 加载 + 小行

| 操作 | 结果 |
|---|---:|
| volume 一次性加载 | 1287–1337 ms（约 2.5–2.6 GiB/s） |
| managed 加载后 | 3400 MiB |
| `shrink_memory` 后 private / pager | 3464 MiB / 0 |
| 插入 10k meta 行 | 22.0–22.5 ms |
| 小行 SELECT p50/p95/p99 | **0.003 / 0.003 / 0.005–0.012 ms** |
| 小行 UPDATE autocommit p50/p99 | **0.030 / 0.05–0.07 ms** |
| 100 行批量 UPDATE | 0.20–0.22 ms |

### 3.2 Archive 文本 BLOB

| 文本大小 | codec | 存储大小 | 写入 | 读取 | WAL after |
|---|---:|---:|---:|---:|---:|
| 1 MiB | none | 1.00 MiB | 2.1 ms | 0.5 ms | 33.6 MiB |
| 1 MiB | gzip | 0.01 MiB | 0.1 ms | 1.0 ms | 33.7 MiB |
| 10 MiB | none | 10.00 MiB | 12.1 ms | 3.4 ms | 43.9 MiB |
| 10 MiB | gzip | 0.07 MiB | 0.3 ms | 6.5 ms | 44.1 MiB |
| 50 MiB | none | 50.00 MiB | 263 ms | 24 ms | 94.3 MiB |
| 50 MiB | gzip | 0.34 MiB | 3.7 ms | 33 ms | 94.3 MiB |

- `wal_checkpoint(TRUNCATE)`：约 29 ms，WAL 清到 0。
- 50 MiB archive 读写之后小行延迟基本不变：SELECT p50/p99 0.004/0.006 ms，UPDATE 0.026/0.049 ms。
- 文本 gzip 压缩比非常高（50 MiB → 0.34 MiB），但读取要解压（50 MiB 约 33 ms）。
- 方差说明：首次运行中 50 MiB raw 写入出现 4.37 s、checkpoint 686 ms 的异常；重复运行恢复为 263 ms / 29 ms。应按范围看，不要当稳定常数。

### 3.3 Mask 加载/卸载与确定性释放

| 操作 | 时间 | managed | private | WS |
|---|---:|---:|---:|---:|
| 14 个 mask 全加载 | 200–209 ms | 3638 | 3801–3818 | 3780–3796 |
| 全部卸载 + GC | 7–8 ms | **3401**（回到 volume 基线） | 3785–3802 | 3764–3781 |
| 最大 mask 连续加载 15 次 | p50 34–36 ms / p95 43–47 ms | 稳定在 **3462** | 3637–3693 | 3640–3666 |
| 每次卸载 GC | p50 12.9–13.7 ms / p95 16.6–37.3 ms | | | |
| final `shrink_memory` | 6–7 ms | 3462 | 3684 | 3656 |

关键观察：

- **managed 会确定性回落**：14 个 mask 卸载后从 3638 回到 3401 MiB；15 次循环 managed 稳定在 3462，无泄漏增长。
- **private/working set 不会同步回落**：卸载后 private 仍约 3.7–3.8 GiB，`shrink_memory` 只清 SQLite pager（0），不会让 .NET/OS 立刻归还堆页。逻辑内存释放是确定的，进程 RSS 立刻下降不是。
- `auto_vacuum=0`；删除后的 free page 回收本次未测。

---

## 4. 内存压缩原型

对全部 7526 个 mixed block（235.19 MiB bitset）编码：

| codec | 编码后 | 相对 bitset | encode | decode | enc µs/blk | dec µs/blk | 400-block 解码估计 |
|---|---:|---:|---:|---:|---:|---:|---:|
| bitset（现状，复制） | 235.19 MiB | 1.000 | 85 ms | 12 ms | 11.3 | 1.5 | 0.61 ms |
| wordlist | **89.85 MiB** | 0.382 | 72 ms | 80 ms | 9.6 | 10.6 | 4.26 ms |
| setbits(delta) | 266.96 MiB | 1.135 | 264 ms | 315 ms | 35.0 | 41.8 | 16.74 ms |
| **adaptive** | **74.57 MiB** | **0.317** | 153 ms | 53 ms | 20.3 | 7.0 | 2.79 ms |

- 逐块自适应选择可以把全部 mask 内存从 235 MiB 降到约 **75 MiB（-68%）**。
- 这是全量解码估计；实际一个 z 切片只包含约 100 多个 mixed block（最大 mask 1945/17 ≈ 114），按 adaptive 7 µs/block 估算每切片解码约 **0.8 ms**，仍远低于 50 ms。
- 代价是加载/使用时需要把 gzip 块解码后再转成压缩表示（全量 adaptive 编码 153 ms，最大 mask 约 40 ms），以及随机体素访问需要先解码 block。
- `setbits(delta)` 对当前混合密度反而更大；wordlist 是主要收益来源。

### 4.1 关于 near-full 块的补充检查

单独统计了“接近满”的 mixed block：

| 类别 | block 数 | 当前内存 |
|---|---:|---:|
| exact full（`state=1`，已是 `Block.Full` 单例） | 54 | 0 |
| ≥99% 填充但仍为 mixed | 28 | 0.88 MiB |
| ≥95% 填充但仍为 mixed | 55 | 1.76 MiB |

结论：near-full 块确实存在（阈值分割的满块内有少量非 mask 点），但只占 mixed block 的 0.7%，全部优化也只有约 1.8 MiB 收益。压缩收益主要来自**低填充率的稀疏 block**（尤其两个最大的阈值 mask：`阈值 [22639, 28597]` 平均填充 1.9%，`阈值 [0, 23433]` 平均 21%）。给自适应编码额外加入“反码/记录 0 位”的 near-full 编码，按保守 payload 估算只再多省约 **6 MiB**（从约 78.9 MiB 到 72.9 MiB，量级上与 C# adaptive 74.6 MiB 相当）。

---

## 5. COW 原型

使用最大 mask `阈值 [22639, 28597]`（1945 mixed，60.8 MiB）：

| 操作 | 时间 | 额外内存 |
|---|---:|---:|
| 深拷贝 | 6.4 ms | +60.8 MiB |
| COW snapshot | **0.02 ms** | +0.0 MiB（仅指针/引用） |
| 改 1%（19 blocks） | 0.1 ms | +0.6 MiB |
| 改 10%（194 blocks） | 0.7 ms | +6.1 MiB |
| 改 50%（972 blocks） | 4.1 ms | +30.4 MiB |
| 400-block 位平面复制（切片近似） | 11.2 µs | — |

相关的存储去重潜力：全部 mask 的 mixed block 做内容哈希，7526 个中有 **4912 个唯一（34.7% 重复）**；如果做存储层 block 去重，原始 block payload 可从 235 MiB 降到 153.5 MiB。

---

## 6. 内存随机访问基线

| 操作 | 结果 |
|---|---:|
| 随机体素读（体数据） | **38.7 ns**（26 Mlookups/s） |
| 随机 512 KiB block 扫描 | **34.8 µs**（14,358 MiB/s） |
| 随机体素读（mask） | **16.3 ns**（61 Mlookups/s） |
| 随机 32 KiB mask block 复制 | **0.6 µs** |

---

## 7. 结论

1. **50 ms 切片**：内存 volume/mask 全部远低于预算（volume 最慢 YZ 约 8 ms）；mask 的 DB-backed 单切片也只有 3.5–6.1 ms，但考虑其余渲染步骤后不值得走 DB 直读；volume DB 切片 127 ms 超出预算，必须常驻内存。
2. **全量加载**：SQLite volume 866 ms vs 现有 1431 ms；mask 总量 224 ms vs 246 ms；托管内存完全一致 3637 MiB。
3. **长会话**：小行 select 约 3 µs、update 约 30 µs；50 MiB archive 写入约 0.26 s / 读取 24 ms，小行延迟不受影响；WAL checkpoint 约 29 ms。managed 卸载确定回落（14 mask 卸载后回到 3401 MiB），但 private/WS 不立刻回落，需要以 managed/预算为准。
4. **内存压缩**：adaptive wordlist 可省约 68% mask 内存，解码约 7 µs/block；收益主要来自稀疏块而非 near-full 洞。编码成本约 20 µs/block；当前 mask 总内存相对 3.4 GiB volume 较小，可作为可选优化而非首版必须。
5. **COW**：快照 0.02 ms/几乎零内存；改 1%/10%/50% 只需 0.6/6.1/30.4 MiB；存储层还有 34.7% 重复块可进一步去重。
6. **长会话包含 volume**：没有观察到 DB 带来的额外运行时内存开销；volume 加载一次后 page cache 可清到 0，托管内存与现有格式一致。
7. **方差与边界**：磁盘/WAL 写入有波动（50 MiB archive 写入一次 4.37 s、一次 263 ms）；重建数据库冷/热差异 11.5 s vs 27.7 s；所有切片/加载为 warm cache；阶段 3 未测；COW 原型使用原始 payload，不是最终 `Big3DBitMap` 实现；`auto_vacuum=0` 下免费页回收未测。

## 8. 原始日志索引

| 文件 | 内容 |
|---|---|
| `01-build.txt` | 建库与行数/页数 |
| `02-bench.txt` | 全量加载、mask、随机块/切片、体积 |
| `03-mem-existing.txt` | 现有格式内存 |
| `04-mem-sqlite-16/256/1024.txt` | SQLite 内存与 page cache |
| `05-tune.txt` | 页面/表结构/mmap/单 BLOB 调参 |
| `06-slices.txt` | 内存与 DB-backed 切片 |
| `07-session.txt` / `07-session-repeat.txt` | 长会话、小行、archive、mask 释放 |
| `08-compress.txt` | 内存压缩 codec |
| `09-cow.txt` | COW 原型 |
| `10-mem-random.txt` | 内存随机访问基线 |
| `11-verify.txt` | 随机体素校验（0 mismatches） |
