# 可迁移图库数据区与 SQLite 索引：设计定稿与实现记录

> 更新：2026-12-18  
> 状态：**已实现，D1–D9 定稿**。用户批准 D1、D3–D9，并将 **D2 调整为必须使用 SQLite**（为后续标签和搜索做准备）。  
> 关联记录：[开发记录](../development-history.md) · [架构](../architecture.md) · [测试验收](../verification.md)

## 1. 目标与最终形态

把“小的固定配置”与“可整体搬家的图库仓库”分开：图库索引和缩略图放在用户可选的 `StoreRoot`（例如 `D:\MeowGalleryData`）；启动先显示缓存，再按设置做增量校对；源目录改名/移动后可以重新定位，稳定 `ImageId` 与缩略图继续沿用；任何操作都不改写原图。

```text
ConfigRoot（固定，很小）                          StoreRoot（可迁移，例如 D:\MeowGalleryData）
  bootstrap.json         activeStore 指针 ─────▶  store.json          StoreId / formatVersion
  bootstrap.prev.json    上一份指针               library.sqlite       SQLite 主索引（WAL）
  settings.json          界面/启动校对偏好         library.prev.sqlite  上一修订版（SQLite 在线备份）
  error.log / startup-error.log                  thumbnails/          缩略图缓存
                                                 store.lock           单实例独占锁
                                                 catalog.v1.bak       仅旧版迁移后保留

原图仍在原处，只读引用：C:\Photos\...、E:\DCIM\Camera\...
```

> 首次默认运行时 `StoreRoot == ConfigRoot`，两者位于同一目录；一旦用户更改数据位置，配置区保持很小，图库索引和缩略图整体位于新位置。

## 2. 定稿决策 D1–D9

| # | 定稿 | 实现 |
|---|---|---|
| D1 | 固定 ConfigRoot + 可整体迁移 StoreRoot（索引与缩略图一起） | `AppPaths` 拆成 `ConfigRoot` / `StoreRoot`；设置与 bootstrap 固定在 ConfigRoot |
| D2 | **SQLite**（用户修改原推荐） | Windows 自带的 `winsqlite3.dll`（SQLite 3.43.2）+ 零依赖 P/Invoke 封装；WAL、外键、`synchronous=NORMAL`、`busy_timeout=5000` |
| D3 | 稳定关联：`SourceId + RelativePath + FileStamp(FileSize, ModifiedUtcTicks)` + 稳定 `ImageId` | SQLite `sources` / `images` 表；可选 `file_key` 预留；严格内容哈希未启用（D8） |
| D4 | 启动默认首屏后后台增量校对 | `StartupCheckMode.Background`（延迟 850 ms）；可选 Manual / Always |
| D5 | 更改位置默认复制到新位置并切换、旧缓存保留作回滚 | `StoreRelocationService` 暂存复制 + 校验 + 原子指针切换；旧 Store 不自动删除 |
| D6 | 单活动 Store + `previousStore` 回滚 | bootstrap 保存 active/previous；设置里可恢复上一位置；不做多图库并行 |
| D7 | 旧缓存不自动删除，显式清理 | 迁移/切换/回滚均保留旧位置；仅“清理缩略图缓存”显式删除当前缩略图 |
| D8 | 默认快速签名，严格哈希可选/后续 | `FileSize + ModifiedUtcTicks` 判断复用；`file_key` 字段已预留，未实现严格哈希界面 |
| D9 | 设置里提供启动校对模式开关 | “存储与启动设置…”窗口中的三个模式；写入 ConfigRoot 的 `settings.json` |

## 3. 路径解析与 bootstrap

启动优先级：

1. 命令行 `--data-dir <目录>`；
2. 环境变量 `MEOWGALLERY_DATA_DIR`（兼容旧 `PICVIEWER_DATA_DIR`）；
3. 正常模式：便携（exe 旁 `portable.flag`）→ `<exe>\Data` 为 ConfigRoot；否则 `%LOCALAPPDATA%\MeowGallery`；再读 `bootstrap.json.activeStore`；
4. 默认或指针异常：ConfigRoot 自身。

`--data-dir` / 环境变量是**隔离沙箱**：同一目录同时作为 ConfigRoot 与 StoreRoot，忽略该目录中已保存的 bootstrap 指针（保留命令行/测试/开发语义）。普通启动默认 `StoreRoot == ConfigRoot`。

`bootstrap.json` 很小，仅包含 `schemaVersion`、`activeStore`、`previousStore`、`storeId`、`updatedAt`。`BootstrapStore.Save` 先写临时文件并 `WriteThrough/Flush(true)`，已有文件通过 `File.Replace` 替换并生成 `bootstrap.prev.json`。主文件损坏时读取回退到 prev；都不可读回退默认位置并给提示。

`store.json` 保存 `formatVersion: 2`（指新数据区格式代际，**不是**旧的二进制 v2）、`storeId`、`createdAt`、`appVersion`。`storeId` 必须与 SQLite `meta.store_id` 一致；不一致或主库损坏时，若 `library.prev.sqlite` 健康且 StoreId 匹配则自动恢复，否则进入显式恢复界面。

## 4. SQLite 存储

### 4.1 为什么是 Windows 自带 SQLite、没有新增 NuGet

本机无法访问 NuGet，也没有 Microsoft.Data.Sqlite 包。Windows 11 自带 `C:\Windows\System32\winsqlite3.dll`（SQLite 3.43.2，THREADSAFE=1，支持 FTS5/JSON/RTREE）。Core 中新增轻量封装 `PicViewer.Core.Sqlite.SqliteConnection/SqliteStatement`：UTF-8 参数绑定、最后一次插入/错误码、事务、WAL checkpoint、SQLite Online Backup API。每次操作用短生命周期连接（`FULLMUTEX` + `busy_timeout=5000`），并另用 `store.lock` 做同一数据区的独占实例锁。

测试验证了 `PRAGMA quick_check`、WAL 往返、在线备份、锁冲突、损坏识别，以及 FTS5 `MATCH` 可用（仅验证能力；尚未接 UI 搜索触发器）。

### 4.2 Schema（`PRAGMA user_version = 8`，v4 标签表 + v5 AI 台账 + v6 描述 + v7 指纹 + v8 双语名）

```sql
meta(key TEXT PRIMARY KEY, value TEXT NOT NULL)
  -- store_id, schema_version, created_utc_ticks, revision, saved_at_utc_ticks, app_version

sources(
  source_id TEXT PRIMARY KEY,          -- Guid "N"
  root_path TEXT NOT NULL COLLATE NOCASE UNIQUE,
  display_name TEXT,
  added_utc_ticks INTEGER NOT NULL,
  last_seen_utc_ticks INTEGER NOT NULL DEFAULT 0,
  kind TEXT NOT NULL DEFAULT 'folder') -- 'folder' 或 'file'（单文件来源）

images(
  image_id TEXT PRIMARY KEY,           -- 稳定 Guid "N"
  source_id TEXT NOT NULL REFERENCES sources(source_id) ON DELETE CASCADE,
  relative_path TEXT NOT NULL COLLATE NOCASE,
  file_size INTEGER NOT NULL,
  modified_utc_ticks INTEGER NOT NULL,
  created_utc_ticks INTEGER NOT NULL,
  width INTEGER NOT NULL, height INTEGER NOT NULL, orientation INTEGER NOT NULL,
  metadata_read INTEGER NOT NULL, metadata_version INTEGER NOT NULL DEFAULT 1,
  file_key TEXT,                       -- 预留可选物理身份
  captured_ticks INTEGER, captured_offset_minutes INTEGER,
  latitude REAL, longitude REAL, altitude_meters REAL,
  camera_maker TEXT, camera_model TEXT, lens_model TEXT,
  album TEXT, keywords TEXT, title TEXT, copyright TEXT,
  iso_speed INTEGER, exposure_time_seconds REAL, f_number REAL, focal_length_mm REAL,
  UNIQUE(source_id, relative_path))

-- schema v4：旧占位 tags/image_tags 已移除，改为类型化标签库（详见 tag-system.md）
-- schema v5：再加 AI 文件桥任务台账 ai_tag_runs / ai_tag_run_images（详见 ai-integration.md）
-- schema v6：tag_types 加 description TEXT NOT NULL DEFAULT ''，供自定义标签库的 AI 判断说明
-- schema v7：image_tag_assignments 加 definition_hash TEXT NOT NULL DEFAULT ''，供标签过期判定
-- schema v8：tag_types/tag_values 加 name_en TEXT NOT NULL DEFAULT ''，供英文标签显示

exclusions(source_id TEXT REFERENCES sources(source_id) ON DELETE CASCADE,
           relative_path TEXT COLLATE NOCASE,
           excluded_utc_ticks INTEGER NOT NULL,
           PRIMARY KEY(source_id, relative_path)) -- 右键从图库删除后的持久排除
```

索引：`idx_images_source`、`idx_images_modified`、`idx_images_captured`、`exclusions` 索引与 v4 标签索引。类型化标签库、每类型“无”属性、人工 Override/AI 标签与筛选已在阶段 10 实现，详见 [tag-system.md](tag-system.md)。

磁盘只存 `relative_path`，不重复存完整路径。文件夹来源载入时校验相对路径（不能为根路径、不能含 `.`/`..`、必须位于来源根下）再由 `Source.RootPath + RelativePath` 解析内存中的 `FilePath`；单文件来源的 `RootPath` 是完整文件路径，`RelativePath` 必须等于该文件名，解析结果就是该文件。`DateTimeOffset` 保存 ticks + 偏移分钟；`captured_at`、`latitude` 等可空。

`SchemaVersion = 8`。旧 schema v1–v7 → 同一事务升级：补 `sources.kind`、`exclusions`、类型化标签表/种子、AI 台账、`tag_types.description`、`image_tag_assignments.definition_hash`（v7 回填指纹）；v8 加 `tag_types.name_en`/`tag_values.name_en`，填内置英文名/回退 key 并用含 nameEn 的新算法重算指纹；统一更新 `meta.schema_version` 与 `PRAGMA user_version=8`。失败回滚，旧库仍可读取；v1 legacy `catalog.bin` 迁移直接生成当前 schema。`StoreDescriptorStore.IsValidStore` / `SqliteCatalogStore.IsHealthyDatabase` 接受可升级的版本 1–8。

### 4.3 增量保存、备份与恢复

- 每次扫描先在内存构造新结果，再用一个 `BEGIN IMMEDIATE … COMMIT` 事务：
  1. 删除移除的图片/来源（外键级联）；
  2. upsert 来源（更新根路径、显示名、last_seen）；
  3. 只 upsert 新增/修改/重新归属的图片；
  4. 更新 `meta.saved_at_utc_ticks`，**内容变化时** `revision += 1`。
- **无内容变化**（未变化重扫）：仅更新来源 `last_seen` 与 `saved_at`，不写图片行、不轮换备份、不提升 revision。
- **内容变化**且 `revision > 0` 时，先用 SQLite 在线备份 API 把当前主库复制到 `library.prev.sqlite`（先写临时文件再原子替换），再执行新事务。这样上一修订版始终可用。
- 打开主库：`OpenExistingStore` 校验 `user_version`（1–8，低于 8 自动升级到 8）、`meta.store_id` 与 `store.json` 一致、读取元信息；`Load()` 解析全部来源/图片，损坏或不可读抛 `StoreCorruptedException`。LibraryService 捕获后检查 `library.prev.sqlite` 的 `quick_check` 和 StoreId，匹配则把损坏主库改名为 `library.sqlite.corrupt-<timestamp>`，复制备份恢复并带提示继续；无可用备份则抛 `StoreCorruptedException` 进入恢复界面，不静默空库。
- 打开期间 `StoreLock.Acquire` 以 `FileShare.None` 打开 `store.lock`，同一 Store 第二个实例初始化抛 `StoreInUseException`。当前策略是拒绝第二实例（没有只读写模式）。

## 5. 扫描、稳定身份与离线

在 `LibraryService` 中：

- 候选文件用 `Directory.EnumerateFiles` 递归枚举（`IgnoreInaccessible=true`，跳过 `ReparsePoint|System`），只保留支持的图片扩展名；先完成一个来源的枚举，枚举成功才把它的候选并入。来源离线或枚举异常时保留旧记录并计 `UnavailableSources`。
- 以 `(SourceId, RelativePath)`（大小写不敏感）找旧记录；`FileSize` 与 `ModifiedUtcTicks` 都一致则复用旧元数据，不调用 `WindowsPropertyMetadataReader.Read`。相对路径相同但签名变化→保留 `ImageId`，重新读取元数据并 upsert。
- 新增文件→新 `ImageId` 并读取元数据；完整成功枚举的在线来源中缺失文件→删除记录。失败来源的记录不删。
- 多个来源重叠时同一物理路径只索引一次（按来源顺序首个归属）。如果所属来源被移除但另一来源仍覆盖该文件：同路径旧记录可重新归属到新来源，保留 `ImageId`/元数据，只改 `SourceId`/`RelativePath` 并 upsert，不重读元数据。移除来源会删除其归属记录；原图不动。
- `ScanSummary` 含 `TotalFiles`、`ReusedFromIndex`、`MetadataRead`、`FailedMetadata`、`UnavailableSources`、`Duration`，以及 `SourcesAdded/Removed/Relocated`；进度阶段为“正在查找图片来源…”→“正在校对照片信息…”→“扫描完成”。

### 5.1 单文件来源（2026-12-18 增补）

- 需求：除了添加文件夹，还可以只把**特定的一张图片文件**加入图库，而不是把整个所在目录都说成来源。
- `LibrarySource.Kind = File`：`RootPath` 直接保存所选图片的完整路径，`DisplayName = 文件名`，`source_id` 仍为新 Guid，`images.relative_path = 文件名`；路径唯一约束允许同一目录的多张单文件各自成为来源，也允许之后再加目录来源。
- `LibraryService.AddFileSourcesAndScanAsync(filePaths)`：只对传入的存在且受支持的图片文件建立 `file` 来源；忽略目录/不支持/已覆盖的路径（已有同根来源、图片已按路径索引、或文件位于已有 folder 来源根下）。先持久化来源再扫描，只读取明确选择的文件；同目录其他图片不会自动发现，除非之后显式添加文件夹来源或逐个添加。
- `RescanCoreAsync` 对 `file` 来源不调用 `Directory.EnumerateFiles`：仅 stat `RootPath` 对应文件，缺失/不可访问则该来源计离线并保留记录。同一物理文件被多个来源覆盖时仍按来源顺序首个归属（已有 folder 来源中的文件会被跳过，因此 UI 也会提示已在图库中）。
- 单文件来源重命名/移动后，侧栏离线来源“定位”使用文件选择器调用同一个 `RelinkSourceAsync(sourceId, newFilePath)`：新文件须存在、受支持、归属其他来源则拒绝；扫描时如果 `(SourceId,newFileName)` 没有旧 key，但该单文件来源有旧记录，则用其 `ImageId`；大小/修改时间一致时直接更新相对路径与 FilePath 并 upsert，不重读元数据、缩略图 v4 键继续命中；签名变化时沿用 ImageId 并重读该一张。移除文件来源后若仍有文件夹来源覆盖该文件，同样 re-home 保留 ImageId。
- `AppViewModel`：`AddImageFilesAsync`（侧栏“添加图片文件”/`Ctrl+Shift+O`/OpenFileDialog 支持多选）、`AddPathsAsync`（拖放/命令行：目录走 `AddFoldersAsync`，受支持图片文件走 `AddImageFilesAsync`；混合拖入时目录已覆盖的文件不重复建单文件来源）。`--add-file <图片文件>` 与位置参数文件走同一路由。单文件来源侧栏计数/筛选/离线检测/定位/移除使用 `SourceId` 或精确路径匹配，不按目录前缀误判。
- UI：侧栏在“添加文件夹”下新增“添加图片文件”按钮；单文件来源使用独立图片图标、显示文件名和完整路径 tooltip；离线定位打开图片文件选择器。README/截图同步更新。

### 5.2 右键从图库删除图片（2026-12-18 增补）

- **只删图库索引，不删原文件**：`LibraryService.RemoveImageAsync(Guid imageId)`；`AppViewModel.RemovePhotoAsync` 复用 `RunScanAsync` 刷新投影；`MainWindow` 在网格缩略图卡片与详细列表行提供右键 `ContextMenu`，菜单项显示所点图片文件名，确认框明确“不会删除或修改原文件”。
- **文件夹图片**：在一次 `RescanCoreAsync` 事务中删除图片行并插入排除记录 `ImageExclusion(sourceId, relativePath, excludedUtcTicks)`；`_excludedKeys` 在扫描时过滤候选（在候选并入前判断），所以移除/重新打开库/F5/后台校对都不会把它加回来。若同一物理路径被多个重叠文件夹来源覆盖，对所有覆盖的 folder 来源各写一条排除，避免另一个来源立即 re-home 回来。移除某个来源时 `exclusions` 随外键级联删除；重新添加该文件夹即可恢复其照片。
- **单文件来源**：删除唯一照片同时移除该 `file` 来源（不再保留 0 项来源）；重新显式“添加图片文件”可重新加入并得到新 ImageId。若该文件还被子目录/其他来源覆盖，也给覆盖文件夹写入排除避免立刻回流。
- **原子性与内存**：`ApplyScanChanges` 增加 `addExclusions` 参数，在同一 `BEGIN IMMEDIATE … COMMIT` 中写 exclusions 与删除图片；成功后才把 `_excludedKeys = exclusionsForScan` 并更新内存投影，失败不改内存状态。排除不改变原图哈希/mtime；删除后 ContentChanged=true 会备份上一修订、revision+1。
- **持久化/升级**：schema v3 exclusions；v4 类型化标签库；v5 AI 任务台账/文件桥；v6 AI 描述；v7 定义指纹/过期；v8 双语显示名 `name_en` 并重算指纹；v1–v7→v8 自动事务升级，已用 SQLite Catalog 测试覆盖。
- **验证**：Release 自动化新增第 9 组（只移除选中、原图不变、F5/新实例重扫不复发、重叠来源同时排除、移除来源后级联清除并可重新添加恢复、单文件删除同时移除来源并可重新添加、mtime/hash 不变）；临时 WPF STA 验证程序调用真实 MainWindow 右键菜单打开、选中正确照片、Tag 携带正确 PhotoItemViewModel，以及 ViewModel 删除/重扫/单文件来源移除。详见 [verification.md](../verification.md)。

## 6. 启动校对与设置窗口

`AppSettings.StartupCheckMode` 存在 `ConfigRoot\settings.json`（旧版无此字段时默认 Background）：

| 模式 | 行为 |
|---|---|
| **后台增量校对（默认）** | 先绑定缓存立即显示；`OnLoadedAsync` 安排约 850 ms 后延迟任务（可被关闭/模式切换/手动操作取消或跳过），再后台调用 `RescanAsync`；完成后有新增/变化或离线来源时以 Toast 说明 |
| 仅手动 F5 | 启动只看缓存，不自动枚举或校对；F5/刷新按钮才扫描 |
| 每次立即校对 | `OnLoadedAsync` 立即启动 `RescanAsync`（UI 消息循环继续响应，不阻塞首帧绘制） |

“存储与启动设置…”窗口（`StorageSettingsWindow`）：

- 显示当前数据位置、类型（默认/用户指定/临时隔离）、StoreId 短码、修订号；
- 若 bootstrap 有合法 `previousStore`，显示上一位置并启用“恢复上一位置”；
- 按钮：更改位置…、恢复上一位置、打开数据目录、清理缩略图缓存；
- 三个启动模式 RadioButton 绑定 ViewModel，写入设置；
- 底部显示索引摘要与当前缓存统计，并提醒数据区包含元数据/预览，不应放公开共享目录。

侧栏缓存卡片保留原“清理缩略图缓存”，新增“存储与启动设置…”入口。

### 6.1 恢复界面

若 `bootstrap.activeStore` 指向不存在/不可用的数据盘，或自定义位置缺少图库索引，或索引损坏且无可用备份，VM 进入 `HasStorageError=true` 状态，主窗口显示全屏恢复遮层（不显示空图库假装成功）：

- 标题与原因（被占用/索引损坏/位置不可用）；
- 明确说明“原图不会被改动，恢复操作不会删除旧数据”；
- “重试”、“选择其他位置…”、“在默认位置新建”。

“在默认位置新建”仅在用户确认后执行：默认位置已有合法库则使用它；默认位置主库损坏且不可恢复时，将损坏文件改名为 `.corrupt-<timestamp>` 保留，再创建新 SQLite 数据区；旧数据不删除。自定义位置缺失时不会静默新建空库，必须用户通过恢复/设置动作明确新建或切换。`SwitchActiveStoreCoreAsync` 更新 bootstrap 后初始化新 LibraryService；失败时尽量回滚指针、恢复旧 LibraryService 并抛错。

## 7. 来源重新定位（原图目录移动/改盘符）

- 侧栏来源仅当 `IsAvailable=false`（离线）时显示“定位”按钮（`SourceFilterViewModel.ShowRelink`）；点击用文件夹选择器选新根。
- `LibraryService.RelinkSourceAsync(sourceId, newRoot)`：规范化并验证目录存在、不与另一来源根相同；如果该来源有旧记录而新根没有任何支持图片则拒绝（防止错选空目录清空索引）；进入与普通扫描相同的 `(SourceId, RelativePath)+FileStamp` 流程。匹配文件保留 `ImageId`、元数据、不重新读元数据；新根多出的文件新增，缺失的旧记录在成功枚举后移除；根路径和显示名更新到 SQLite sources 行。
- 如果当前侧栏筛选/选中的正是该来源，VM 将选中路径/`settings.SelectedSource` 更新为新根；当前选中照片按 `ImageId` 在刷新后恢复。
- 旧 v3 缩略图键含绝对路径；v4 键改用 ImageId，所以重定位后同文件继续命中缩略图。`RelinkSourceAsync` 的失败不会提交内存/数据库的新来源状态。

## 8. 缩略图缓存键 v4 与目录切换

```text
SHA256("pv-thumb-v4|maxDim|ImageId|FileSize|ModifiedUtcTicks|Width|Height|Orientation|ext") 前 16 字节十六进制
```

`imageIdentity = ImageId.ToString("N")`；若手工构造记录缺 ImageId 则回退 `path:<RelativePath 或 FilePath 大写>`（用于非图库/测试记录）。`ThumbnailService.BuildCacheKey(record,maxDim)` 为静态入口；`GetLegacyCacheKey` 保留 v3 公式仅用于迁移。JPEG 家族用 `.jpg`，透明 PNG 等用 `.png`；内存 LRU、磁盘命中、并发合并、清理逻辑不变。

`ThumbnailService.SetCacheDirectory(newDir)` 让同一个服务实例切换当前缓存目录并递增 `ChangeVersion`；统计和清理只作用于当前目录，不删除旧位置文件。迁移/切换位置时 VM 调用此方法，让后续缩略图从新 StoreRoot 的 `thumbnails/` 读取/写入。

## 9. 更改位置：复制并切换 / 切换现有 / 回滚

### 9.1 复制并切换（默认）

`StoreRelocationService.CopyCurrentStoreAsync(paths, targetRoot, progress, ct)`：

1. 校验目标不与当前 StoreRoot 相同、不互相包含；目标为空/不存在（非空拒绝，避免覆盖杂项目录）。如果所选目录有合法现有数据区（`store.json` + 可读 SQLite 且 StoreId 匹配），UI 会提示“切换使用现有图库”，不复制不合并。
2. 在目标父目录创建 `targetRoot.migration-<guid>` 暂存；对当前 SQLite 使用 **Online Backup API** 写暂存 `library.sqlite`（不直接拷贝活动 WAL 裸文件）；若存在 `library.prev.sqlite` 也复制；复制 `thumbnails/` 目录（派生数据个别在途文件消失可忽略）；保存带相同 StoreId/CreatedAt 的 `store.json`。
3. 验证暂存库 `quick_check` 与 StoreId 一致、缩略图计数收集完成。失败清理暂存，不改 bootstrap。
4. `Directory.Move(staging, targetRoot)`（目标空目录则先移除空目录），返回 StoreId、revision、缩略图数。
5. VM 在持有操作门并处于 `IsRelocating=true` 遮罩下，更新 bootstrap（`activeStore=target`、`previousStore=旧根`、storeId）→ 释放旧 LibraryService/锁并切换 `AppPaths` → 初始化新 LibraryService → `ThumbnailService.SetCacheDirectory(newThumbs)` → 刷新投影与缓存统计。成功 Toast 说明旧缓存保留用于回滚。

如果新库初始化失败：保存回滚 bootstrap 指向旧根/旧 previous、还原 `StoreRoot`、重新初始化旧 library、恢复缩略图目录并刷新；若连回滚也失败，进入恢复界面并保留错误。暂存复制失败不改 bootstrap/旧库。旧 Store 目录不自动删除；用户可手动清理。

### 9.2 切换现有 / 新建 / 恢复上一位置

- `SwitchToExistingStoreAsync(target)`：`StoreDescriptorStore.IsValidStore` 校验通过后只改 bootstrap 并切换（不复制、不合并），`previousStore=当前根`。
- `CreateNewStoreAtAsync(target)`：仅空/不存在目录，新建 `SqliteCatalogStore.CreateNewStore()`（新 StoreId），再切换；旧数据保留。
- `RestorePreviousStoreAsync()`：检查 `bootstrap.previousStore` 为合法数据区，再调用切换；切换后 previous 变成刚才的当前根，因此可以在两个位置之间来回切换。
- 设置窗口的“更改位置…”：若目标自身/其 `MeowGalleryData` 子目录已是合法图库则询问切换现有；否则默认目标为 `<selected>\MeowGalleryData`（如果所选目录名已是 `MeowGalleryData` 则用其本身）；非空且非法的目标拒绝；本次写操作在确认后执行。

位置迁移过程中遮罩显示“正在复制图库索引…/正在复制缩略图缓存…”等文字，按钮不可用；本轮不提供界面上的中途取消按钮（可关闭应用取消，暂存随后清理）。旧库位于 `StoreRoot` 内且未迁移时，`store.lock` 防止同一 Store 的并发写。

## 10. v1 `catalog.bin` 一次性迁移

- 仅当新 SQLite 不存在、StoreRoot 下存在旧 `catalog.bin` 时触发（正常启动的旧便携 `Data` / `%LOCALAPPDATA%\MeowGallery`）。
- 用旧 `CatalogStore` 读取全部来源和记录（保留旧类仅用于迁移/测试）；为每个来源生成新 `SourceId`，每个记录生成新 `ImageId`，按最长匹配来源根算 `RelativePath`，无归属的旧记录回退父目录来源；保留原元数据字段、`FilePath` 按新来源解析。写入新建 SQLite（`ReplaceAll`）并 `store.json`；把旧 `catalog.bin` 改名保留为 `catalog.v1.bak`。
- 对每条旧记录同时计算旧键 v3 与新键 v4（相同 maxDim 480）；旧 `thumbnails/<oldKey>.<ext>` 存在则 `File.Move` 为 `<newKey>.<ext>`，失败只跳过，之后懒重建。索引迁移不访问原图，元数据读取器调用 0 次。
- 迁移失败/中断：清理未完成的新 DB/描述符/备份，原 `catalog.bin` 不被改名或删除，下次可重试；若旧索引本身损坏则进入 `StoreCorruptedException` 恢复提示。旧程序不能读新 SQLite；需要降级时使用 `catalog.v1.bak`（重命名回 `catalog.bin` 并移除/改名 SQLite 文件）。
- 不提供 v2 二进制（原方案 D2 已被用户修改为 SQLite）。

## 11. 实测性能（本机 Release）

完整数据见 [benchmark-results.md](../benchmark-results.md)，日期 2026-12-18。摘要：

| 场景 | 结果 |
|---|---:|
| 100,000 条修改日期排序（中位数） | 新→旧 18.5 ms；旧→新 16.9 ms |
| 100,000 条名称自然排序（中位数） | 316.4 ms |
| SQLite 索引大小（checkpoint 后） | 33.74 MB |
| 100,000 条首次完整写入（单事务） | 2519 ms |
| 打开 + 载入解析 100,000 条（3 次中位数） | 260.3 ms |
| 增量：改 1 + 新增 1 + 删除 1（含事务与上一版在线备份） | 120 ms |
| 无内容变化的心跳/来源 last_seen 更新（20 次平均） | 2.62 ms/次 |
| SQLite 在线备份到独立文件（100,000 条） | 106 ms · 33.74 MB |
| 30 张示例图：冷扫描 / 重新打开 SQLite / 未变化重扫 | 76 ms / 2.1 ms / 4 ms |
| 30 张缩略图：首次生成 / 全新服务实例 v4 磁盘命中 | 164 ms / 4 ms；缓存约 507.5 KB |

说明：SQLite 首次建档比 v1 二进制顺序写慢、100k 载入 260 ms 高于原二进制目标的 ≤100 ms；这是用户为未来标签/搜索能力明确选择 SQLite 的取舍。日常未变化校对、delta 写、心跳和 30 张示例启动仍为毫秒级；首屏只读缓存、后台校对不阻塞渲染。以上为本机实测，不是跨机器保证。

## 12. 自动化与验收覆盖

`dotnet run --project tests/PicViewer.Core.Tests/PicViewer.Core.Tests.csproj -c Release` 现有 **12 组**：

1. 排序：自然名称/修改日期升/降序。
2. SQLite Catalog：建库/StoreDescriptor、全字段快照往返、delta/心跳/备份/锁/FTS5；新库种子化 2 个标签类型/每类唯一无，`SaveTagAssignments` manual 标签写回；schema v1–v7→v8 自动升级（保留来源/kind/图片/StoreId/标签，补 description/hash/name_en；v7→v8 回填英文名并按新算法重算指纹）。
3. ConfigRoot/StoreRoot：bootstrap 往返/回退、隔离会话、设置往返与旧 JSON 默认 Background、损坏设置回退、环境变量优先级、路径工具。
4. Windows 元数据：拍摄时间/GPS/相机/方向/透明 PNG/损坏文件，SHA-256 与 mtime 不变。
5. 缩略图/预览 v4：v4 键与 ImageId/FileStamp 相关且不依赖绝对路径；方向四象限、Alpha、内存/磁盘命中、并发合并、失败与清理、`SetCacheDirectory`、预览取消；源文件 SHA-256/mtime 不变。
6. LibraryService 生命周期：首次 4 张 4 次读取/损坏图失败；新实例载入 0 次读取；未变化重扫 0 读取/不升 revision；mtime 变仅重读 1 张且 ImageId 保留；新增/删除/离线保留/恢复复用；重定位复用、空目录拒绝；重叠来源去重与移除父来源后 re-home 保留 ImageId（不重读）；移除最后来源；StoreLock 冲突；备份恢复（上一修订 2）；全流程源文件哈希不变（主动改 mtime 的相机副本除外）。
7. 旧版迁移 + 数据区复制：v1 `catalog.bin` → SQLite（0 元数据读取、ID/相对路径、`catalog.v1.bak`、v3→v4 缩略图改名）；重开 0 读取；`StoreRelocationService` 复制 SQLite+缩略图+store.json、旧区保留、目标有效/同 StoreId；bootstrap 切换后 0 读取并命中迁移后的缩略图；非空/内部目标拒绝。
8. 单文件来源：只添加所选文件不带上同目录其他图片、重复添加无副作用、重启载入与未变化重扫 0 元数据读取、同目录第二张需显式添加、重命名文件后单文件“定位”保留 ImageId 且不重读（签名一致）、改 mtime 只重读该张、离线保留/恢复复用、之后显式添加包含目录只新读未加入的那张、移除单文件来源后由文件夹来源 re-home 保留 ImageId、移除最后来源、全程原图哈希与未主动改 mtime 的文件 mtime 不变。
9. 图库删除：`RemoveImageAsync` 只移除选中图片、F5 与新实例重扫不复发（排除记录持久化、候选不计入、元数据 0 读取）、重叠根/子目录来源都写入排除、移除来源级联清除排除并可重新添加恢复全部、单文件来源删除随唯一照片移除且可重新添加（新 ImageId）、再次校对不恢复、原图 SHA-256 与 mtime 不变。
10. 标签系统：默认标签库/无属性、人工 manual Override、AI 建议跳过人工/替换旧 AI/置信度限制、人工在 AI 后覆盖、重启持久化、删除级联、JSON 任务导出/结果回写/未知值或版本不匹配拒绝、原图哈希不变；UI 与 CLI 的额外验收见 [verification.md](../verification.md) 与 [tag-system.md](tag-system.md)。
11. AI 队列/文件桥与批量删除：AddedImageIds 只在首次见到新 ImageId 时报告；批量 AI 入队跳过全 manual 图片并写入仅含选中图的 outbox job（runId/reason）；合法结果轮询应用后 3 applied/1 skippedManual、归档 processed、重复 poll 幂等；新 run 取代重叠旧 queued、旧结果忽略、新 run 可更新旧 AI；未知 value 标 failed 并归档 error；取消只影响 queued auto-import run；`RemoveImagesAsync` 单次 revision/备份、排除持久化、missing 计数、原图 hash+mtime 不变。WPF `AiQa` 验收见 [verification.md](../verification.md) 与 [ai-integration.md](ai-integration.md)。
12. 自定义标签库与过期机制：配置校验/JSON 往返、按 key 保留 TypeId/ValueId、修改类型名/说明或值名使旧标签过期（过期 manual 不再算 Override/不进入 job/匹配筛选按 None）、下次 AI 建议写回前清除过期并写入当前定义指纹、未改标签保持有效、删除值/类型级联与排队任务取消、恢复 `builtin-v1`；`TagExpiryQa` 真实结构化编辑窗口 + 自定义“画质”类型经 DSH CLI 返回 AI 标签并清掉过期旧标签，详见 [verification.md](../verification.md) / [tag-system.md](tag-system.md)。

另外，本轮还通过一个临时 WPF STA 验证程序（用 Release `MeowGallery.dll`，不在发布包中）实际执行 `AppViewModel` 流程：添加 30 图 → `RelocateStoreAsync` 到另一目录（同一 StoreId、30 图、旧根保留、bootstrap active/previous 正确、缩略图目录切换）→ `RestorePreviousStoreAsync` → `SwitchToExistingStoreAsync` → `CreateNewStoreAtAsync`（空库）→ 切回 → 模拟重启时自定义根缺失（`HasStorageError`，不显示空库，`Retry` 仍失败，`RecoverWithDefaultStoreAsync` 回到 30 图默认库）→ 损坏默认主库+备份（进入恢复，显式新建空库，旧损坏文件改名归档）。全部通过。

Release 桌面 UI 通过进程内真实 `MainWindow` 自检与 `RenderTargetBitmap` 截图验证（详见 [verification.md](../verification.md)）：4 个演示来源 30 张；新增的“存储与启动设置”窗口可渲染（`（截图未随仓库提供）`），三个模式与数据区信息显示正常；首次空库引导、网格、元数据、列表、灯箱截图重新生成。

### 本轮已实现范围与边界

- 未实现：标签库配置/增删界面（阶段 10 已有默认标签库、右侧标签与筛选、AI 接口）、FTS 搜索接线、严格哈希校验 UI、`FileKey` 同卷改名匹配、孤立缩略图自动 GC、界面内取消复制迁移、按 `SourceId` 持久化侧栏选中项（当前仍以更新后的来源路径字符串保存/同步）。这些均留作后续，不影响 D1–D9 本轮承诺的行为。
- 源文件只读边界：扫描/重定位/迁移/缩略图/预览的自动化断言覆盖 SHA-256 与 mtime；所有写入仅发生在 ConfigRoot/StoreRoot。
- 单实例写锁当前直接拒绝第二个实例；不提供只读并行模式。
