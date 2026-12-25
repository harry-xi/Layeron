# 3D 模型存储设计（SQLite 工程库内部格式）

> 状态：计划（尚未实现）
> 范围：单个 SQLite 工程库中 3D 模型的内部表示、生命周期与内存策略
> 相关：`design-notes/SQLITE_STORAGE_MIGRATION.md`（体数据 / mask 迁移）
> 通用 Blob API 见 `design-notes/BLOB_STORAGE_API.md`。
> 渲染器：Mew3D 原型位于 `D:\learn\Mew3D`，目前主要用于验证 UI 框架与内嵌 GL 绘制面；渲染器本身可改。

## 0. 本文不锁定的内容

本文只确定**内部网格格式、资产/实例语义、生成/平滑/变换流程和内存策略**。

数据库表结构、元数据字段、provenance 的具体格式、资产库范围（工程内 / 全局）等，后续单独详细设计；文中的 schema 只是占位示意，不应视为最终结构。

## 1. 约束与前提

- 内部格式完全由我们控制；唯一必须保留的标准接口是 **STL 导入/导出**。
- 3D 模型是**独立资产**，不与 mask 建立硬关联。
- 当前规模（约 200 万三角形）单个 mesh 即可处理，**不需要 parts/拆分/LOD**。
- 模型可以进行生成、平滑、变换、着色、显隐等操作。
- 目标之一是节约内存，避免无意义的数据副本和带宽浪费。
- 不包含纹理、UV、材质图；最多是单色 tint。
- 渲染器使用索引三角形网格、GPU 静态上传；具体顶点布局可以调整。

## 2. 核心决定

1. **内部只存规范网格，不存 STL 字节作为内部表示**。STL 只用于导入/导出。
2. **规范网格使用平面流（SoA）**：positions、normals、可选 indices 分开存放，不做 interleaved。
3. **两种布局自适应**：
   - `soup`：每个三角形 3 个独立顶点，法线按面重复；**不存索引**，渲染走非索引 draw。
   - `indexed`：共享顶点 + 索引，法线按顶点；平滑后的模型使用这种布局。
4. **颜色不进顶点**：模型颜色放在实例的 tint，作为 uniform；改色不重建几何。
5. **模型 = 不可变 asset + 实例**：asset 只存几何；实例存名称、变换、tint、显隐。多个实例共享同一 asset 和 GPU buffer。
6. **变换不烘焙**：用 TRS 存在实例上；只有“应用变换”或导出时才生成新 asset。
7. **生成 / 平滑产生新 asset**：输入可以是 mask、另一个 asset 或外部文件；结果快照独立保存，provenance 只记录、不做外键依赖。
8. **一个 asset 一个 mesh，不拆 parts**。未来若需要 LOD/分块，再扩展格式版本。

## 3. 规范网格格式（L3M2）

单个 asset 存储为一个 gzip 压缩的 BLOB。解压后是版本化的二进制容器：

```text
L3M2
├─ header
│   ├─ magic "L3M2", version u16
│   ├─ flags u32            // layout, position/normal encoding, two-sided
│   ├─ vertexCount u32
│   ├─ triangleCount u32
│   ├─ bounds min/max (6 × f32，本地空间)
│   ├─ position scale/bias (可选，6 × f32；i16 编码时使用)
│   ├─ stream offsets/sizes
│   └─ codec / reserved
├─ positions   // 3 × f32，或 3 × i16（归一化到 bounds）
├─ normals     // 3 × f32，或 2 × i16 octahedral
└─ indices     // u32；仅 indexed 布局存在
```

要点：

- **soup 布局**：`vertexCount = 3 × triangleCount`，`indices` 流不存在；渲染器直接 `drawArrays`。
- **indexed 布局**：`indices` 为 u32；若 `vertexCount ≤ 65535`，上传 GPU 时可自动转 u16。
- **位置编码**：
  - 默认 `f32`，无损，适合外部 CAD/工程 STL。
  - 可选 `i16 + scale/bias`：适合体素派生模型；位置精度约为包围盒的 1/65535。
- **法线编码**：
  - 默认建议 `oct16`（2 × int16，八面体映射），视觉误差约 1e-4 弧度，显存/内存比 f32 少 2/3。
  - 保留 `f32` 选项，供需要逐位一致的场景。
- **颜色**：不设 per-vertex color 流。tint 放在实例；将来如需逐顶点颜色，可新增可选流并提升版本号。
- **压缩**：整个容器 gzip；header 留 codec 字段，未来可切 zstd/brotli。
- **完整性**：资产按未压缩规范字节 + 编码/布局计算 SHA-256，用于去重与损坏检测。
- **大小**：当前规模下压缩后约 10–14 MiB/大模型，远低于 1 GB BLOB 上限，不需要分块。若未来单资产压缩后超过数百 MiB，再引入 chunk 表。

### 实测体积（gzip，两个真实 STL）

| 表示 | 1.98 M 面 | 0.66 M 面 |
|---|---:|---:|
| 原始 STL | 13.90 MiB | 4.45 MiB |
| 规范：pos f32 + normal f32（SoA） | **11.88 MiB** | 3.82 MiB |
| 规范：pos f32 + normal oct16 | 11.20 MiB | 3.62 MiB |
| 规范：pos i16 + normal oct16 | 10.68 MiB | 3.45 MiB |

结论：规范格式比 STL 源文件小 15–23%，同时避免每次加载时解析和重算法线。

## 4. 内存策略

重构前的 Mew3D 原型使用 interleaved `position+normal+color`（9 float）+ u32 index；2M 面 soup 约：

- 顶点 6M × 36 B = 214 MiB
- 索引 6M × 4 B = 24 MiB
- CPU 与 GPU 各一份，合计约 476 MiB

现在 Mew3D 已改为平面流网格，默认 STL 导入路径是 soup + f32 位置 + oct16 法线、无颜色：1.98M 面实测约 90.6 MiB 顶点流、无索引，对应下表第 3 行。

目标/实测（2M 面，soup）：

| 方案 | 每三角形 | CPU 数组 | 相对旧版 |
|---|---:|---:|---:|
| 旧版 9f + 索引 | 120 B | 238 MiB | 基准 |
| pos f32 + normal f32，无索引 | 72 B | 142 MiB | -40% |
| pos f32 + normal oct16（已实现默认） | 48 B | **95 MiB** | -60% |
| pos i16 + normal oct16 | 30 B | **59 MiB** | -75% |
| 平滑 indexed（V≈T/2） | ~24 B | ~47 MiB | -80% |

具体措施：

1. **独立 VBO**：positions/normals 直接按平面数组上传，不做 CPU interleave。
2. **soup 不建索引**：省掉 24 MiB CPU/GPU 索引与生成时间。
3. **无 per-vertex color**：每个顶点少 12 B；颜色用 instance tint。
4. **oct16 法线**：顶点数据再省 1/3；渲染器在 shader 中解码。
5. **可选 i16 位置**：体素派生模型可接近无损地压缩；外部模型默认 f32。
6. **GPU 上传后释放 CPU 数组**：`Mesh` 只保留 bounds、计数和 GPU handle；需要时从 DB 重新解压上传。
7. **懒加载 + LRU**：只有可见/选中的模型占内存；多实例共享 GPU buffer。
8. **零拷贝加载**：从 BLOB 解压直接写入 `float[]`/`short[]`/`int[]`，不经过 `MemoryStream`；渲染器提供接管数组所有权的构造，避免 `Clone`。
9. **不存双份**：内部规范网格已经是唯一几何来源，不再保留 STL 源文件；导出时按需生成。

## 5. 资产与实例

- `asset`：不可变几何 + 尺寸/局部 bounds + 编码信息 + hash。可被多个实例引用。
- `instance`（模型列表中的一项）：`asset_id` + 名称 + TRS 变换 + tint + 显隐 + 排序。
- 操作语义：
  - 重命名 / 改色 / 移动 / 缩放 / 旋转 / 显隐：只更新实例。
  - 平滑 / 生成 / 应用变换 / 编辑：生成新 asset，再让实例指向它。
  - 删除实例：asset 按引用计数回收；provenance 不持有硬引用。
- 资产按 hash 去重；重复导入同一个 STL、或相同参数生成两次，只存一份。

TRS 建议：

- 平移 3 × f32
- 旋转 4 × f32（quaternion）
- 缩放 3 × f32
- 共 10 个 float；比 16 float 矩阵省空间，也更容易编辑。
- 非均匀缩放时，渲染器用逆转置变换法线。

局部 bounds 存在 asset；世界包围盒按实例变换计算，用于构图。

## 6. 生命周期与流程

### 导入 STL

1. 解析 binary/ASCII STL。
2. 根据导入选项决定布局：
   - 默认：soup，保留/重算面法线。
   - `SmoothNormals`：按位置焊接、平均法线，生成 indexed。
   - `WeldVertices`：按 (position, normal) 焊点，生成 indexed 或减少顶点。
3. 生成 L3M2（法线可转 oct16），gzip，算 hash，写 asset（可去重）。
4. 创建实例（默认 transform 单位矩阵、tint 取导入颜色）。
5. 原始 STL 字节不保存；需要时从 asset 重新导出。

### 从 mask/其他输入生成

1. 运行生成器（VoxelFaces / MarchingCubes / 其他）。
2. 直接输出规范网格：VoxelFaces 通常是 soup；Marching Cubes 可按共享顶点输出 indexed。
3. 写 asset；provenance 记录来源 mask id / 参数 / 生成器版本，但**不做外键、不建立依赖**。
4. 创建实例。之后 mask 修改不会影响该 asset；需要更新时重新生成一个新 asset。

### 平滑

1. 输入 asset → 焊接顶点（indexed）→ Taubin / Laplacian → 重算法线。
2. 默认**烘焙结果**，存为新的 indexed asset；provenance 记录父 asset hash 与算法参数。
3. 不平滑时保留原 asset；若原 asset 无其他引用则回收。
4. 平滑结果天然是 indexed，内存比 soup 小很多。

### 变换

- 默认只改实例 TRS。
- “应用变换”是显式操作：把 TRS 烘焙进 positions/normals，生成新 asset。
- 导出 STL 时默认使用实例的世界变换结果（或提供“以本地坐标导出”选项）。

### 加载 / 卸载

- 工程打开：只读实例和 asset 元数据，不读几何。
- 模型第一次可见/被选中：读 BLOB、解压到数组、创建 GPU mesh、上传。
- GPU 上传后：可选释放 CPU 数组；再次需要时从 DB 重新加载。
- 实例隐藏/工程切换：CPU 数组可释放；GPU buffer 按 LRU 或显存预算驱逐。
- 多实例共享同一个 GPU mesh。

### 导出 STL

- 从规范网格按需生成 binary STL。
- soup 直接写三角形；indexed 遍历索引并计算面法线。
- STL 不携带颜色与 per-vertex normal，导出会丢失 smooth shading；这是格式限制，应在 UI 说明。内部 asset 不受影响。

## 7. 渲染器改动（已在 Mew3D 实现）

Mew3D 已从 interleaved 9-float + 强制索引重构为通用平面流网格：

1. `Mesh` 使用独立的 positions / normals / colors 流和可选 32-bit index；新增 `CreatePlanar`、`CreateQuantized`、`FromOwnedStreams`。
2. `MeshLayout.Soup` 没有索引，渲染走 `glDrawArrays`。
3. 颜色流可选；缺省时 shader 使用白色，实例 tint 继续作为 uniform。
4. `MeshPositionFormat.Float32/Int16` 与 `MeshNormalFormat.Float32/Oct16` 由 shader 解码；STL 导入默认 `Oct16`。
5. `FromOwnedStreams` 接管数组所有权；`ReleaseCpuData()` / `ReleaseCpuDataAfterUpload` 可释放 CPU 副本。
6. GPU buffer 缓存仍按 `Mesh` 身份；同一个 asset 的多个实例共享一个 `Mesh` 和一份 GPU buffer。
7. 异步加载/上传仍由应用层负责（Mew3D 是同步渲染控件）。
8. 网格保持静态；几何变化创建新 `Mesh`。

实测（真实 STL，默认 soup + f32 位置 + oct16 法线 + 无颜色）：

- 1.98M 面 / 5.94M 顶点：约 90.6 MiB 顶点流，加载约 381 ms；
- 0.66M 面 / 1.97M 顶点：约 30.1 MiB，加载约 79 ms。

数字来自本机，包含磁盘读取和 oct16 编码，不代表稳定基准。

## 8. 渲染器原型的现状与判断

Mew3D 目前主要用于验证 MewUI 与内嵌 GL surface 的交互，不是最终渲染器。它的以下方向大概率保留：

- 索引三角形网格、32-bit index（小网格 16-bit）；
- 静态不可变网格、GPU buffer 按身份缓存；
- per-instance transform / tint；
- 无材质/纹理。

与存储直接相关的旧限制已经消除：

- `StlLoader.Load(string/Stream)` 对可 seek 流按批解析，不再复制整个文件；forward-only 流仍先缓冲。
- `Mesh.Create` 仍是复制式便利 API；`FromOwnedStreams` 提供零拷贝接管。
- soup 不再创建索引。
- 顶点布局可平面、可量化；颜色可选。


## 9. 与体数据 / mask 的关系

- 模型不持有 mask 外键，也不需要在 mask 删除时级联删除。
- 生成模型的 provenance 可以记录来源 mask；只是审计/重新生成的信息。
- 模型可以存在于没有任何体数据的工程中。
- 体数据 / mask 的 SQLite 方案见 `design-notes/SQLITE_STORAGE_MIGRATION.md`；两者共享同一个工程库，但表之间不强制关联。

## 10. 待定项

以下留给后续的数据库/元数据详细设计：

- 资产库范围：工程内唯一，还是允许全局共享库。
- `mesh_assets` / `models` 的最终字段与索引；是否引入独立的 `instances` 表。
- provenance 的 schema（JSON、typed columns、版本迁移）。
- 默认编码策略：所有资产 f32，还是默认 oct16 / i16。
- CPU 数组释放策略：默认释放还是配置项；重新加载的延迟预算。
- 平滑/生成结果：烘焙 vs 存配方 + 按需重建；是否两者都支持。
- 是否保留原始 STL 源（用于字节级回退/审计），默认倾向不保留。
- 压缩 codec：gzip / zstd / brotli 的最终选择；是否需要按资产选择。
- 资产回收策略：引用计数、mark-and-sweep、或工程级 GC。
- 未来 LOD / parts / 流式的格式版本演进。
- 拾取：当前按“全量加载后在 CPU 内存中做”设计；若将来需要 DB 级空间索引，再单独设计（不建议按三角形建 R*Tree）。

## 11. 落地阶段

**阶段一：最小可用**

- L3M2（soup/indexed，f32 + 可选 oct16）。
- STL 导入/导出。
- asset + 实例、hash 去重、懒加载。
- 生成 / 平滑输出新 asset。
- 实例 TRS / tint / 显隐。

**阶段二：内存优化**

- SoA + 独立 VBO、non-indexed draw、uniform tint。
- oct16 法线、可选 i16 位置。
- GPU 上传后释放 CPU 数组、LRU、异步上传。

Mew3D 侧已经实现 SoA/独立 VBO、non-indexed soup、oct16/i16、`ReleaseCpuData`；LRU 与异步上传仍属于应用层（渲染控件本身保持同步）。

**阶段三：演进**

- 派生资产 / 配方重建（如需要）。
- LOD / parts / 流式（若规模增长）。
- 压缩 codec 评估与替换。

## 12. 参考

- `D:\learn\Mew3D\README.md`（渲染器能力与当前限制）
- `D:\learn\Mew3D\src\Mew3D\Scene\Mesh.cs`（顶点布局、索引、bounds）
- `D:\learn\Mew3D\src\Mew3D\Scene\StlLoader.cs`（STL 导入、焊接/平滑选项）
- `Layeron.Plugins.Model3D`（现有 STL 导入、表面生成、STL/GLB 导出）
- `Layeron.Plugins.ModelSmooth`（Taubin / Laplacian 平滑）
- `design-notes/SQLITE_STORAGE_MIGRATION.md`（体数据 / mask 迁移）
