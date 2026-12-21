# 喵喵图库（Meow Gallery）架构设计

> 更新：2026-12-18。当前版本已从 v1 的自定义二进制单索引升级为 **ConfigRoot + 可迁移 StoreRoot + SQLite** 架构；历史设计取舍见 [可迁移缓存定稿](design/relocatable-cache.md) 与 [开发记录](development-history.md)。

## 设计目标

1. **一屏完成基础浏览**：来源、缩略图/列表、大图与元数据在同一窗口内联动。
2. **原图零写入**：图库是“索引 + 视图”，不复制、不移动、不重命名、不写入原图。
3. **缓存优先、后台校对**：首屏只读小配置 + SQLite 索引快照；首屏后按设置做增量校对；未变化文件不重读元数据、不重解码缩略图；UI 线程不被元数据读取/解码阻塞。
4. **可迁移、可恢复**：固定 ConfigRoot 保存 bootstrap/settings/logs；StoreRoot 可整体搬到 D 盘，包含 SQLite 索引、备份、缩略图和 StoreDescriptor；有 StoreLock、上一修订备份、恢复界面与回滚指针。
5. **零第三方运行时依赖**：WPF + .NET 10 + Windows 自带 WIC / Property System / `winsqlite3.dll`（SQLite 3.43.2）；不引入 NuGet 包、不启动本地 Web 服务。

## 技术选择

| 层 | 选型 | 理由 |
|---|---|---|
| 界面 | WPF（.NET 10，x64 Release） | 编译型、成熟虚拟化容器、原生 Windows 渲染；XAML 主题便于做出完整桌面视觉 |
| 图片解码 | WPF `BitmapImage`/`TransformedBitmap`（底层 WIC） | 原生 JPEG/PNG/TIFF/… 解码器，支持按尺寸解码、色彩管理和冻结后跨线程传递 |
| 元数据 | Windows Property System（`SHGetPropertyStoreFromParsingName` + `IPropertyStore`） | 一次属性存储读取多个标准字段，避免自己解析各家 EXIF/方向/编码差异 |
| 名称排序 | `shlwapi.StrCmpLogicalW` | 资源管理器同款自然、大小写不敏感排序 |
| 索引 | **SQLite WAL**（`library.sqlite`，Windows 内置 `winsqlite3.dll`） | 原生事务/外键/在线备份/崩溃恢复；为后续标签与搜索铺底；零 NuGet、核心用 P/Invoke 封装 |
| 缩略图缓存 | 磁盘 JPEG/PNG + 内存 LRU + 并发合并；键 v4 | 透明来源用 PNG 保留 Alpha；JPEG 源用质量 86 的 JPEG 控体积；键由 ImageId+文件签名决定，源/缓存目录搬迁仍命中 |

## 模块

```text
PicViewer.Core
  AppPaths                     ConfigRoot（固定）与 StoreRoot（可迁移）、bootstrap 指针解析
  AppSettings / SettingsStore  设置/窗口/StartupCheckMode、损坏回退
  Storage/BootstrapStore       bootstrap.json + bootstrap.prev.json 原子保存/回退
  Storage/StoreDescriptor       store.json 与 StoreId 一致性；StoreDescriptorStore.IsValidStore
  Storage/StoreLock             每 StoreRoot 的 FileShare.None 独占锁
  Storage/SqliteCatalogStore    SQLite schema/全量导入/delta 事务/心跳/在线备份/完整性校验
  Storage/StoreRelocationService 暂存复制 SQLite+缩略图+描述符，校验，发布目标目录
  Storage/StorageExceptions     StoreUnavailable / StoreCorrupted / StoreInUse
  Sqlite/SqliteNative.cs        零依赖 winsqlite3 P/Invoke 封装（连接、语句、事务、backup）
  Models/ImageRecord             ImageId/SourceId/RelativePath + 元数据展示字段
  Models/LibrarySource           SourceId/RootPath/DisplayName/Added/LastSeen/Kind（Folder 或 File）
  Models/TagModels, TaggingJobModels, AiTagQueueModels, TagLibraryConfiguration  类型化标签库/无属性/description、分配/建议、AI 任务与结果 JSON、run 台账、标签库配置 codec/校验/变更预览
  Metadata/WindowsProperty…     只读属性系统读取 + WIC 尺寸回退
  LibraryService                 来源/图片生命周期、增量扫描（AddedImageIds）、re-home、重定位、v1 迁移、备份恢复、标签/批量删除 API
  AiTagQueueService              持久 AI 队列：outbox/inbox 文件桥、去重/取代/取消、轮询校验、原子应用、归档
  IAiTaggingWorker / DshCliTagWorker  本地 AI 引擎接口；内置 DSH CLI headless 子进程（自动检测、生成 patch、读图分类、JSON 校验）
  CatalogStore                  仅保留为旧 v1 PVCT 迁移/测试夹具的读取和写出
  PhotoComparer                  名称自然排序、修改日期排序与确定性平局规则
  Imaging/ThumbnailService       懒加载缩略图、v4 缓存键、可变缓存目录、磁盘+内存 LRU、并发去重
  Imaging/PreviewService         大图缩放解码、小容量 LRU、取消与失败返回 null
  Imaging/LruCache               线程安全通用 LRU
  PathUtility / ImageFileTypes   目录规范化、前缀判定、扩展名白名单

PicViewer (WPF)
  App.xaml(.cs)                  组合根、参数解析、自检/截图、未处理异常记录
  MainWindow.xaml(.cs)           三栏 UI、灯箱、输入、滚动同步、DWM 标题栏、恢复/迁移遮罩
  StorageSettingsWindow.xaml(.cs) 存储、启动与 AI 设置窗口（位置、迁移、回滚、启动校对模式、AutoTagOnImport 开关/队列状态）
  TagLibrarySettingsWindow.xaml(.cs) 自定义标签库 JSON 配置窗口（导入/导出/恢复内置/校验/变更预览/保存应用）
  ViewModels/AppViewModel        投影（来源/标签过滤 + 排序 + 行分块）、扫描/预览/存储切换/恢复、AI 队列轮询、通用批量选择
  ViewModels/SourceFilterViewModel 来源项：SourceId、Count、离线状态、ShowRelink、IsSingleFile
  ViewModels/TagViewModels       右侧标签选项/来源徽标/过期徽标、侧栏标签筛选选项
  ViewModels/TagLibraryEditorViewModels 结构化标签库编辑器（类型/值 INotifyPropertyChanged 视图模型、增删/排序/None 单选框）
  ViewModels/BatchViewModels     可插拔批量动作（update-ai-tags / delete-from-library）
  ViewModels/PhotoItemViewModel  弱引用缩略图、显示格式化、选中状态、IsBatchSelected
  Controls/RoundedImage          轻量自绘圆角适配图片控件
  Themes/Theme.xaml              色板、按钮、分段控件、卡片、滚动条样式
```

## 目录与启动

```text
ConfigRoot（固定）                           StoreRoot（可迁移）
  bootstrap.json / .prev.json                 store.json
  settings.json                               library.sqlite (+ -wal/-shm 运行时)
  error.log / startup-error.log               library.prev.sqlite
                                              thumbnails/
                                              store.lock
                                              catalog.v1.bak（旧版升级后）
```

- 便携：exe 旁 `portable.flag` → `<exe>\Data` 为 ConfigRoot；否则 `%LOCALAPPDATA%\MeowGallery`。
- `--data-dir` 或环境变量 `MEOWGALLERY_DATA_DIR`（兼容 `PICVIEWER_DATA_DIR`）：该目录同时作为 ConfigRoot 与 StoreRoot，隔离会话忽略已存 bootstrap（保持开发/测试语义）。
- 正常启动读 `bootstrap.json.activeStore`；`previousStore` 用于回滚。损坏主 bootstrap 回退 `.prev`，都坏回退默认位置。
- 首次默认 `StoreRoot == ConfigRoot`。自定义位置不可用/缺索引时**不静默新建空库**，进入恢复界面。
- `AppViewModel.InitializeAsync` 只在成功初始化时 `IsStorageReady=true`；否则 `HasStorageError=true`，`MainWindow` 显示恢复遮罩（重试/选择其他位置/默认位置新建）。显式新建/切换/回滚由 `SwitchActiveStoreCoreAsync` 原子地保存 bootstrap、替换 LibraryService、更新缩略图目录并刷新投影；失败尽量回滚指针和旧库。

## SQLite 索引

- 连接：每次操作短连接，`PRAGMA foreign_keys=ON; synchronous=NORMAL; temp_store=MEMORY`，`busy_timeout=5000`；建库时 `journal_mode=WAL`。`PRAGMA user_version=8`；`store_id` 在 `meta` 表中并与 `store.json` 校验。旧 schema v1–v7 首次打开自动在一个事务升级到 8（分别补 `sources.kind`、`exclusions`、类型化标签表并种子化内置标签库、AI 队列台账、`tag_types.description`、`image_tag_assignments.definition_hash`、v8 `tag_types.name_en`/`tag_values.name_en` 并重算指纹）；`IsValidStore`/`IsHealthyDatabase` 接受可升级的 v1–v8 与当前 v8。
- 表：`meta`、`sources`、`images`、`exclusions`、`tag_types`（含 `description`、`name_en`）、`tag_values`（含 `name_en`）、`image_tag_assignments`（含 `definition_hash`）、`ai_tag_runs`、`ai_tag_run_images`；其余同上。`exclusions(source_id, relative_path)` 是右键从图库删除后的持久排除；`image_tag_assignments` 保存每图每类型单选标签及 `ai/manual` 来源、分配时定义指纹；`ai_tag_runs(...)` + `ai_tag_run_images(run_id,image_id)` 保存 AI 文件桥任务台账（run_images 不设图片外键，保留历史）；旧占位 `tags/image_tags` 表在 v4 升级中移除；FTS5 已验证可用、未建立触发器。
- `sources` 以 `source_id` 为稳定身份，`root_path` 为当前解析入口，`kind` 为 `folder` 或 `file`（单文件来源）；`images` 通过外键属于 source，`UNIQUE(source_id, relative_path)`；只持久化相对路径。文件夹来源的内存 `ImageRecord.FilePath` 由来源根 + 相对路径解析（载入校验路径不得越出根）；单文件来源的 `RootPath` 是完整文件路径，`RelativePath` 等于该文件名，解析结果为该文件。
- `ImageRecord`：`ImageId`、`SourceId`、`RelativePath`、`FilePath`、`FileSize`、`ModifiedUtcTicks`、`CreatedUtcTicks`、宽高/方向、`MetadataRead/MetadataVersion/FileKey?`、拍摄时间 ticks+offset、GPS/设备/镜头/相册/关键词/标题/版权/ISO/曝光/光圈/焦距。
- 事务写：`ApplyScanChanges` 删除移除项→upsert 来源→upsert 新增/变化/重归属图片→更新 meta。无内容变化只更新 last_seen/saved_at（revision 不变、不写图片行、不备份）；有内容变化且 revision>0 时先用 SQLite Online Backup 写 `library.prev.sqlite`，再提交并 `revision+1`。
- 损坏：`OpenExistingStore`/`Load` 捕获 `InvalidDataException`/`SqliteException` 为 `StoreCorruptedException`。LibraryService 若有健康且 StoreId 匹配的 `.prev` 则保留损坏文件为 `library.sqlite.corrupt-<timestamp>` 并替换恢复；否则抛出给 VM 显示恢复界面。
- 锁：`StoreLock.Acquire` 打开 `store.lock` 用 `FileShare.None`；第二个实例初始化抛 `StoreInUseException`。退出/切换时 LibraryService `Shutdown()` checkpoint WAL 并释放锁。

## 扫描与稳定身份

### 图片发现

- `Directory.EnumerateFiles` 递归枚举，`IgnoreInaccessible=true`，跳过重解析点（防符号链接环/OneDrive 占位符触发下载）；只取支持的扩展名。
- 先完成单个来源的枚举到本地列表，成功后才并入候选；来源离线、不存在或枚举异常计入 `UnavailableSources` 并保留其旧记录。
- 重叠来源同一物理路径只索引一次（按来源枚举顺序首个归属）。当归属来源被移除而另一来源覆盖同一文件时，按同路径旧记录 re-home：保留 `ImageId`/元数据，只改 `SourceId`/`RelativePath` 并 upsert，不重读元数据。

### 单文件来源

- 侧栏“添加图片文件”（`Ctrl+Shift+O`，`OpenFileDialog` 可多选）、拖入图片文件、`--add-file <图片文件>`/位置参数图片文件 → `AppViewModel.AddImageFilesAsync`/`AddPathsAsync` → `LibraryService.AddFileSourcesAndScanAsync`。每个选中的文件各建一个 `LibrarySourceKind.File` 来源：`RootPath=完整文件路径`、`DisplayName=文件名`、`SourceId` 新 Guid。
- **只枚举所选文件**（`RescanCoreAsync` 对 file 来源只 stat `RootPath`），不扫描同目录其他图片。已按路径索引或位于已有文件夹来源根下的文件会在添加前被识别并提示已在图库中；同目录其他图片要另行选择，或显式添加该文件夹来源（已覆盖文件仍由单文件来源持有，不重复；之后移除单文件来源会由文件夹来源 re-home 保留 ImageId）。
- 单文件来源在侧栏以图片图标显示，离线判定用 `File.Exists`，筛选计数按 `SourceId` 或精确文件路径匹配（不能用目录前缀 `IsUnder`）。离线“定位”打开 `OpenFileDialog`，`RelinkSourceAsync` 接受新文件路径：重命名但文件签名一致时通过该单文件来源的旧记录保留 ImageId/元数据，不重读；签名变则保留 ImageId 重读该张；不支持/已被其他来源覆盖的文件拒绝。
- `AddFoldersAsync` 仍是文件夹专用；`AddPathsAsync` 负责区分文件夹与图片文件（拖放、启动参数、`--open`/`--add-file` 等），混合拖入时目录已覆盖的文件不重复建单文件来源。

### 复用规则

```text
数据库身份：(SourceId, RelativePath) 大小写不敏感
快速签名  ：(FileSize, ModifiedUtcTicks)
```

- 旧记录同 key 且签名一致 → 复用旧元数据、不调用属性系统；只把内存 `FilePath` 更新为当前来源根解析结果（源根重定位时）。
- 同 key 但签名变 → 保留原 `ImageId`，并行重新读取元数据；新文件 → 新 `ImageId` 并读取；已成功完整枚举的在线来源中缺失文件 → 删除记录。
- 去重、离线保留、旧 v3 缩略图键迁移与重定位规则详见 [定稿](design/relocatable-cache.md)。

### 重新定位来源

- 侧栏离线来源显示“定位”按钮（`SourceFilterViewModel.ShowRelink`），经 `AppViewModel.RelinkSourceAsync` → `LibraryService.RelinkSourceAsync`。文件夹来源打开 `OpenFolderDialog`；单文件来源（`IsSingleFile=true`）打开带图片过滤器的 `OpenFileDialog`。
- 文件夹：校验新根存在、不与另一来源根重复；如该来源已有记录而新根没有任何支持图片则拒绝（不清空旧索引）；随后与普通扫描同一流程按 `(SourceId, RelativePath)+签名` 复用。成功后更新 source root/displayName；若当前筛选选中该来源，更新 `settings.SelectedSource` 并按 `ImageId` 恢复选中照片。旧数据库行只改来源根，图片相对路径、ImageId 不变；缩略图 v4 键不依赖绝对路径，继续命中。
- 单文件：校验新路径存在、受支持、不是其他来源根/文件夹来源内文件；如果新文件名变了但文件签名一致，用该单文件来源旧记录的 ImageId 与元数据直接更新 `relative_path/root_path` 并 upsert，不重读、缩略图继续命中；签名变化则保留 ImageId 重读该张。

### 从图库删除图片（右键菜单）

- UI：网格 `PhotoCard` 按钮与详细列表 `PhotoListBox` 各挂 `PhotoContextMenu`（`x:Shared=False`，菜单项“从图库删除…”）。右键先选中实际点击的 `PhotoItemViewModel`；`PhotoContextMenu_Opened` 设置菜单标题含文件名、`Tag` 保存目标 PhotoItemViewModel（`Closed` 清空 `_contextPhoto`）。确认框明确“只删图库索引，不删原文件”。
- `AppViewModel.RemovePhotoAsync(Guid imageId)` → `LibraryService.RemoveImageAsync`：若图片属于文件夹来源（或任何覆盖它的文件夹来源），为所有覆盖文件夹来源计算 `(sourceId, relativePath)` 排除记录；若存在以该文件为根的单文件来源，则同时移除该单文件来源（重新添加可重新加入）。最后调用 `RescanCoreAsync(ct, remainingSources, addExclusions)`。
- `RescanCoreAsync` 用临时 `exclusionsForScan = _excludedKeys ∪ addExclusions` 在文件夹枚举与单文件 stat 时过滤候选；`ApplyScanChanges(..., addExclusions)` 在同一 SQLite 事务里写入 exclusions、删除图片并 upsert 来源，成功后 `_excludedKeys = exclusionsForScan` 并更新内存投影。`LoadExclusions` 在每次初始化载入排除表，所以重启/F5/后台校对均不会恢复被删图片。删除还会触发 `ContentChanged`：上一修订先备份、revision+1；图片原文件始终只读。
- 排除按来源保存，移除来源会级联清除排除；重新添加同一文件夹来源会恢复被排除的图片。删除单文件来源的唯一照片会移除该来源，重新用“添加图片文件”添加同一文件得到新 `ImageId`。

### 标签系统（schema v4；当前 schema v7 加描述/自定义库/定义指纹）

- **标签库**：`Models/TagModels.cs` 的 `BuiltInTagLibrary` 为唯一默认配置种子（`builtin-v1`）：`content` 内容（照片/动画/截图/无）与 `closeup` 人物特写（无明显特写/足部/手部/胸部/无）；每个类型恰好一个 `is_none` 值（DB 部分唯一索引保证最多一个，`LoadTagLibrary` 校验恰有一个）。首次建库/升级时 `SeedTagLibraryIfEmpty` 写 `tag_types`/`tag_values` 并设置 `meta.tag_library_version`；`LoadTagLibrary` 读取 DB 而非硬编码 UI。
- **自定义标签库（阶段 13）**：`Models/TagLibraryConfiguration.cs`：`TagLibraryCodec`（JSON 序列化/解析 `{version,types[{key,name,description,values[{key,name,isNone}]}]}`）、`TagLibraryRules.Validate`（至少1类型、每类型≥2值且恰一无、key/名称唯一及格式、description上限）、`DefinitionsEqual`、`PreviewChange`（Added/RemovedTypes/Values、RemovedAssignments/RemovedManualAssignments）。`TagLibrarySettingsWindow`（XAML/code-behind）由设置窗口“编辑标签库…”打开：JSON 编辑器、导入/导出文件、填入内置默认、保存并应用；保存前校验/变更预览/破坏性移除确认。`SqliteCatalogStore.ApplyTagLibrary(draft,newVersion,now)` 在一个事务中按 key（忽略大小写）更新/插入类型和值并保留数值 ID/分配；先清 `is_none` 再置每类型唯一 none；删除不在新库中的值/类型（级联分配）；写 `tag_library_version`/revision/saved_at 并备份 `library.prev.sqlite`，draft 中的 ID 忽略。`LibraryService.ApplyTagLibraryAsync` 在 `_scanGate` 内校验/变更预览/生成 `custom-yyyyMMdd-HHmmss-xxxx`（或显式 `builtin-v1`）/调用 store/重载 `_tagLibrary` 与 `_tagAssignments`。`AppViewModel.ApplyTagLibraryAsync` 先 `AiTagQueueService.CancelQueuedRunsForLibraryChangeAsync` 取消 queued run，再应用并重建标签、筛选、投影。`TaggingJobType.Description` 随 job 输出；`DshCliTagWorker.BuildPrompt` 按每个类型 `description` 动态生成 AI 判断说明与允许值。schema v6：`tag_types.description`，v5→v6 添加列并补内置说明；v1–v5 自动升级。
- **过期机制与结构化编辑器（阶段 14，schema v7）**：`TagLibrarySettingsWindow` 改为结构化表单（绑定 `TagLibraryEditorViewModels`：类型/值集合 `INotifyPropertyChanged`、添加/删除/上移/下移/RadioButton“无”绑定；JSON 导入导出仍保留作备份）。`TagLibraryRules.ComputeDefinitionHash(type,value)` 对 `type.Key/Name/Description/value.Key/Name/IsNone` 做 SHA-256，**不含显示顺序/sibling/id**；`image_tag_assignments.definition_hash` 保存分配时指纹，v6→v7 迁移从当前库回填。`IsAssignmentExpired` 比较当前库计算值，fingerprint 不匹配即过期。`PreviewChange` 增加 `ExpiredAssignments/ExpiredManualAssignments` 并计入 `HasDestructiveChanges`；UI 警告列出立即移除与过期数量（人工数）。过期旧标签暂留 DB 为 tombstone：`AppViewModel.RefreshSelectedPhotoTags` 显示 `过期 · 待更新`（选中值按 `none`、不算 manual/AI），`MatchesTagFilters` 把过期行按未标注/None 处理，`TaggingJobCodec.CreateJob` 过滤过期 `existingTags`，`AiTagQueueService.EnqueueAsync` 忽略过期 manual 的 all-manual 跳过判断；`LibraryService.RemoveExpiredAssignmentsForImages` 在 `ApplyAiTagSuggestionsAsync`/`ApplyAiTagRunResultAsync` 解析前调用 `SqliteCatalogStore.DeleteTagAssignments` 清除目标图片全部过期行，再按新 AI 结果写入当前指纹；`SetImageTagAsync`/新 AI 分配均写指纹。删除 key/值/类型仍立即级联删除；修改名称/说明/isNone 则过期等待该图下次更新。测试：`TagExpiryQa` 真实结构化窗口按钮+真实 DSH 更新验证 45 行 PASS。
- **双语显示与英文 key（阶段 15，schema v8）**：`TagTypeDefinition.NameEn` / `TagValueDefinition.NameEn`（`name_en` 两列，可选，空回退英文 key `NameEnOrKey`）；`TagLibraryRules.ComputeDefinitionHash` 现在包含 type/value 的 `NameEn`，因此修改英文显示名也过期旧标签。内置种子双语（Content/Close-up、Photo/Animation/Screenshot/None、No close-up、Foot、Hand、Chest）；v7→v8 加列、已存在行填 key、内置中文名匹配项覆写英文名、清空重算所有 `definition_hash`（不误判旧标签过期）。`AppSettings.TagDisplayLanguage`（`zh-CN` 默认 / `en-US`）经 `SettingsStore` 持久化；主窗口顶栏加 `中文 / EN` 分段单选绑定 `IsChineseTagDisplay`/`IsEnglishTagDisplay`；`AppViewModel` 用 `TypeDisplayName`/`ValueDisplayName`（英文优先 `NameEnOrKey`）在 `RebuildTagFilters` 与 `RefreshSelectedPhotoTags` 输出 `TagFilterTypeViewModel/TagTypeViewModel/TagOptionViewModel` 的名称，来源徽标/提示/标题及 `All` 选项也随开关切换（只做标签相关 UI 的标签语言，其余应用 chrome 仍中文）。结构化编辑器增加 NameEn 列（中文必填、英文可选）；`TagLibraryCodec` JSON 增加 `nameEn`；`TaggingJobType/Value` 也带 `NameEn`。**标签筛选与右侧标签通过重新构建 ObservableCollection 即时刷新，不改存储 key/ID/选中状态**。测试：新增 `BilingualQa` 45 行 PASS（真实结构化窗口/切换中英/持久化/真实 DSH 更新后英文结果）；核心 12 组补充 JSON 往返 NameEn、重复英文名拒绝、v7→v8 迁移不误过期。
- **builtin-v2 分类（阶段 16，仍 schema v8）**：`BuiltInTagLibrary.Version="builtin-v2"`；`Definitions` 将 content 升为 `photo/illustration/anime_frame/game_cg/comic/sketch/render_3d/ui_screenshot/meme/text/none`，closeup 旧值保留并加 `legs/thighs/hips/armpits/navel`，新增 rating `general/suggestive/explicit/none`（全年龄/色图/黄图/无法判断）。`LegacyV1Definitions`＋`CreateLegacyV1Library`/`IsPristineLegacyV1` 保存旧种子供识别；`LibraryService.InitializeAsync` 加载库后若 pristine builtin-v1 则自动 `ApplyTagLibraryAsync(v2, "builtin-v2")`（自定义库不变），按指纹/级联规则老标签失效等待下次更新。旧描述/英文名 backfill 现同时参考 LegacyV1 与新 Definitions（避免旧 animation/screenshot 的英文名/描述缺失）。`TaxonomyQa` 40 行 PASS 验证真实 585 张快照自动升级/过期/新值可写，以及全新 WPF+真实 DSH 返回 `内容=插画(AI) / 人物特写=无(AI) / 内容分级=全年龄(AI)`。下一步支持多标签类型（服装/配饰等本次未加）。
- **多选标签类型（阶段 17，schema v9）**：`TagTypeDefinition.MultiSelect`＋`tag_types.multi_select`（默认 0）；JSON/编辑器的“允许多选”/`multiSelect`、`TagLibraryEditorViewModel.MultiSelect`/`BuildTypes` 全链路。`SchemaVersion=9`：`image_tag_assignments` 主键从 `(image_id,type_id)` 重建为 `(image_id,type_id,value_id)`，`UpgradeSchema(<9)` 建新表复制/改名/重建索引（<8 在英文/哈希回填前先确保 `multi_select` 存在）；旧单选哈希保持（只对多选追加 `selection=multi`），单选↔多选过期该类型旧分配。`SaveTagAssignments` 改成按 `(image,type)` 先 DEL 再 INSERT 整组；`ApplyAiTagRunResult` 按类型 DEL 旧 `assigned_by='ai'` 后插新集合；`LoadTagAssignments`/`DeleteTagAssignments` triple。`LibraryService.SetImageTypeTagsAsync`/`ToggleImageTagAsync`（基于当前有效选择切换；none 清正选、最后正选移除回落 none；整组写 manual），`SetImageTagAsync` 兼容单选；`ResolveAiAssignments` 多选按 group 去重、none 优先、否则全部正选值，任一有效 manual 行冻结整个类型；`ApplyAiTagSuggestionsAsync`/`ApplyAiTagRunResultAsync` 整组替换多行。`TaggingJobType.MultiSelect`、`Instructions`、DSH prompt 说明 multiSelect=true 可返回多条不同 value、false 恰好一条；`ToSuggestions` 拒绝重复值/单选多值/多选 none+正选。`AppViewModel` 多选状态改为 `Dictionary<int,HashSet<int>>`；右侧与筛选模板按 `IsMultiSelect` 切到 `SegmentedCheckStyle` CheckBox（其他单选仍 RadioButton）；`ToggleTagFilter` 同类型所选值 OR/跨类型 AND；`RefreshSelectedPhotoTags` 按有效行显示多个 selected 及有效集合人工/AI/过期徽标。内置 builtin-v2 三类型仍单选；通用能力可在编辑器创建/切换任意类型（本次未添加内置服装/配饰类型）。测试第 13 组 `TestMultiSelectTags`；`MultiTagQa` 80 行 PASS（`docs/multitag-qa-results.txt`）：真实 585 v8→v9、WPF 切换/筛选/编辑器 checkbox、真实 DSH 返回 `天空/建筑/夜色/水面` 四值；截图 11-multi-select-tags.png。核心 Release **13 组**全通过。
- **builtin-v3 内置多选词表（阶段 18，仍 schema v9）**：`BuiltInTagLibrary.Version="builtin-v3"`、`LegacyV2Version="builtin-v2"`；`SeedType.MultiSelect` 进入种子；`LegacyV2Definitions` 保存原 3 个单选种子，`MultiSelectDefinitions` 新增用户确认的 P0+P1 8 类：`outfit`（28+none）、`accessories`（23+none）、`character_features`（9+none）、`pose_action`（23+none）、`props`（14+none）、`scene`（21+none）、`theme`（17+none）、`adult_elements`（22+none）；`Definitions=LegacyV2Definitions.Concat(MultiSelectDefinitions)`，共 11 类型 190 值。`SeedTagLibraryIfEmpty` 绑定 `multi_select`；`CreateLibrary` 传 `seed.MultiSelect`；`CreateLegacyV2Library`/`IsPristineLegacyV2`。`LibraryService.InitializeAsync` 对 pristine v1 或 v2 自动升级到 v3；原 3 类型定义/哈希未变，旧人工/AI 标签维持有效/过期状态，旧 585 图/14 tombstones 保留；自定义库不动。测试：默认/迁移计数 3→11，新增 8 类值集合/多选模式/双语/description 检查，v1→v3、v2→v3 自动升级及旧标签保持，AI 写 outfit 多值；旧测试自定义 `outfit/scene` 改名 `outfit_test/scene_test`；全人工跳过 b 对 11 类型全设 manual。`BuiltinV3Qa` 72 行 PASS（`docs/builtinv3-qa-results.txt`）：真实快照 v2→v3 rev24→25；全新 WPF 右侧 11 行/筛选 11 组、内置 outfit 人工双选/切换/筛选、编辑器；真实 DSH 返回场景元素 5 值、道具车辆等（11 类全 AI），manual outfit on a 保持；截图 12-builtin-v3-tags.png。
- **builtin-v4：closeup 改多选 + foot_decor 足部装饰（阶段 19，仍 schema v9）**：`Version="builtin-v4"`、`LegacyV3Version="builtin-v3"`、`LegacyV3Definitions=LegacyV2Definitions.Concat(MultiSelectDefinitions)`、`CreateLegacyV3Library`/`IsPristineLegacyV3`；`InitializeAsync` 对 pristine v1/v2/v3 自动升 v4。`Definitions` 12 类型：content/rating 单选；closeup（9+none）`MultiSelect=true` 并更新多选 description（可同时 foot/chest/…；no_closeup 互斥提示）；新增 `foot_decor` 17+none（棉袜、黑丝、白丝、其他颜色丝袜、过膝袜、吊袜带、足袋、裸足、高跟鞋、玛丽珍鞋、乐福鞋、运动鞋、靴子、凉鞋、拖鞋、木屐/草履、其他鞋、none；双语名/description）；accessories 去掉 stockings/thighhighs/pantyhose/garter_belt/boots/high_heels → 17+none，description 指向 foot_decor。共 12 类型 202 值（2 单选 15 值+10 多选 187 值）。旧 closeup 分配过期；旧 accessories 已移除值级联删、余行过期；其他类型 hash 未变、active 保留。测试更新为 12 类型/多选模式；新增 v3→v4 pristine 自动升级（旧 content 有效、旧 closeup/accessories 过期、closeup 写 foot+chest、foot_decor 写黑丝+高跟鞋两行）；`BuiltinV4Qa` 90 行 PASS（`docs/builtinv4-qa-results.txt`）：真实 rev30 builtin-v3 populated snapshot（75 分配 62 active/13 expired）→v4 rev31、12 类型；未受影响 active50 保留、旧 closeup/accessories 过期、2 条旧 thighhighs 级联→73 行(50 active/23 expired)，真实副本 closeup/foot_decor 手工多值；全新 WPF 12 行/12 筛选组、closeup 人工足部+胸部、foot_decor 人工黑丝+高跟鞋/切换/筛选/编辑器；真实 DSH 12 类全 AI（closeup=无、foot_decor=无，场景元素 5 值等），manual 保持；截图 13-builtin-v4-closeup-foot-decor.png。
- **分配与 Override**：`image_tag_assignments` 每图每类型最多一个值（单选）。`LibraryService.SetImageTagAsync` 写 `manual`（人工选“无”也是显式 Override）并写当前定义指纹；`ApplyAiTagSuggestionsAsync`/`ApplyAiTagRunResultAsync` 先清理目标图片过期行，再按标签库 key 解析 `TagSuggestion`，跳过同一图片/类型仍有效的 `manual` 项，对未标注/旧 `ai` upsert 为 `ai`（confidence clamp 0..1），写入当前定义指纹；未知图片/类型/值只计数不崩溃。`LoadTagAssignments` 启动载入（读取 `definition_hash`），删除图片/来源由外键级联清理后在扫描内存中重载；`SqliteCatalogStore.SaveTagAssignments`/`DeleteTagAssignments` 与索引共享在线备份/revision/事务。AI 结果只写 SQLite，原图只读。
- **右侧标签 UI**：`AppViewModel.SelectedPhotoTags` 每选中照片按类型生成 `TagTypeViewModel`（选项 `TagOptionViewModel`，含选中/未选中）；无显式分配时有效值为该类型 `NoneValue`，徽标 `未标注`；`manual` 显示 `人工 · Override`、`ai` 显示 `AI`。点击 `PhotoTagValue_Click` → `SetPhotoTagAsync` 写人工；成功后重载分配并刷新。选择照片/扫描/切换 Store 都会刷新。
- **筛选**：`AppViewModel.TagFilters` 每类型一组 `全部/各值`（`TagFilterOptionViewModel.IsSelected`，`SetTagFilter` 更新 `_tagFilters`）；`RebuildProjection` 在来源筛选后加 `MatchesTagFilters(record)`，多类型 AND；有效值缺失时用类型 `NoneValue`。`ClearTagFilters` 清空；侧栏 ViewModel 与 XAML 绑定，清除链接在 `HasActiveTagFilters` 时显示。
- **AI JSON 接口**：`Models/TaggingJobModels.cs` 的 `TaggingJobCodec.CreateJob` 导出 libraryVersion/types/values(含 isNone)/图片 ImageId/路径/宽高/大小/现有标签及来源；`ToSuggestions` 校验结果文档（schemaVersion=1、libraryVersion 一致、已知 type/value；任一错误整批不返回建议）。`App.xaml.cs` 的 `--export-tag-job` / `--apply-tags` / `--tag-report` 在无窗口模式（`ShutdownMode=OnExplicitShutdown`）运行，共用 StoreLock；写回调用 `ApplyAiTagSuggestionsAsync` 并输出 applied/skippedManual/unknown/report。字段与命令详见 [标签系统](design/tag-system.md)。
- **测试**：核心第 10 组标签系统（默认库/无属性、manual override、AI 两轮替换自身/AI 后人工覆盖、持久化、删除级联、JSON 导出/校验/应用/拒绝）、第 12 组自定义标签库（校验/JSON 往返/按 key 保 ID+分配/描述进 job/过期与下次更新清理/移除级联 preview+实际/queued 取消/恢复 builtin-v1）；Catalog 组覆盖 v1–v6→v7 升级（含 v6→v7 指纹回填）。临时 WPF `TagQa`/`AiQa` 验证原标签/筛选与批量；阶段 13 `CustomQa`（36 行，旧 JSON 编辑窗）为历史记录；阶段 14 `TagExpiryQa`（45 行 PASS）真实点结构化编辑窗口的 Add Type/Add Value 按钮、修改值名 → 右侧“过期 · 待更新”且不匹配筛选 → 真实 DSH 更新清除过期并写入当前指纹，得到 `内容=动画 AI / 人物特写=无 AI / 画质=高清 AI`；CLI 端到端导出/应用与非法值退出码 1 仍覆盖。

### AI 自动标签与通用批量操作（schema v5）

- **偏好**：`AppSettings.AutoTagOnImport`（默认 false）存 ConfigRoot `settings.json`；设置窗口“标签与 AI”显示 checkbox、说明、DSH CLI 状态 `DshCliStatusText`、队列状态 `AiQueueStatusText` 与 bridge 目录 `AiBridgeDirectoryDisplay`。开关只在 `_settings.AutoTagOnImport == true` 时影响导入；关→开不回溯；开→关 fire-and-forget 调用 `CancelQueuedAutoImportRunsAsync` 取消 `queued` 且 reason=auto-import 的任务（single/batch 不受影响）。
- **导入触发**：`ScanSummary.AddedImageIds` 在 `RescanCoreAsync` 由 `newById` 与 `oldById` 差集计算（只有首次见到的 ImageId）。`AppViewModel.RunScanAsync` 在扫描成功、刷新投影后若开关开且有新增则 `await EnqueueAiTagUpdateAsync(summary.AddedImageIds, AiTagRunReasons.AutoImport)`；AddFolders/AddImageFiles/Rescan/Relink 只要发现新 ImageId 都走同一路径；无变化重扫/缓存读取/已有文件修改不触发。`EnqueueAiTagUpdateAsync` 按 ≤4 张图片切片成多个 run（DSH headless 上下文/超时预算；`AiTagQueueService.EnqueueAsync` 本身仍接受任意大小），每片仍走同一 outbox/inbox/Override 协议。
- **队列服务**：`AiTagQueueService`（Core）用 `SemaphoreSlim` 串行化 Enqueue/Poll/Cancel；`EnqueueAsync` 过滤不存在图片和所有标签类型都 manual 的图片（返回 SkippedAllManualImageIds），对重叠的旧 queued run 标 `superseded` 并归档旧 outbox/inbox，再 `InsertAiTagRun` 写 `ai_tag_runs`+`ai_tag_run_images` 并从 `TaggingJobCodec.CreateJob(library, now, targetIds, runId, reason)` 生成 `outbox/<runId>.json`（临时文件+rename）。`PollAndApplyAsync` 只处理 queued run 的 `inbox/<runId>.json`：核对 runId、items 的 imageId 必须在 run 范围内、`ToSuggestions` 校验 type/value/libraryVersion；调用 `LibraryService.ApplyAiTagRunResultAsync`（复用 manual 跳过/置信度 clamp/AI 覆盖旧 AI），然后归档 processed；校验或存储异常→ failed + `error.txt`，不自动重试。`CancelQueuedAutoImportRunsAsync` 标 cancelled 并归档 superseded。`GetSummary`/`GetQueuedImageIds` 供 UI 状态。
- **事务**：`SqliteCatalogStore.ApplyAiTagRunResult` 与 `SaveTagAssignments` 同样先备份 `library.prev.sqlite`，在同一个 `BEGIN IMMEDIATE…COMMIT` 中 upsert `image_tag_assignments`（全部 `assigned_by=ai`）、更新 revision/saved_at、并把 `ai_tag_runs` 从 `queued` 改为 `applied`（计数/完成时间）；run 不在 queued 则回滚并抛 InvalidOperationException（旧/重复结果绝不会重复写）。`ai_tag_run_images` 不设图片外键以保留历史；删除图片/来源不影响台账，结果中缺失 imageId 计入 unknown。
- **轮询/生命周期**：VM `InitializeAiQueueAsync` 在 Initialize/切换 Store/回滚成功后构造 `AiTagQueueService` 与 `DshCliTagWorker`，立即 `PollAiQueueOnceAsync`，再启动 `RunAiQueuePollLoopAsync`（约 2 秒）与 `RunAiDshWorkerLoopAsync`（同一 linked cts）；`StopAiQueue` 在 Initialize 开始、Store 切换/失败回滚、Shutdown 调用（取消 cts 会终止 DSH 子进程并保留 queued 以便重开恢复，清空 queued ids、状态 idle）。应用成功时 VM `RefreshFromLibrary` 重读标签并显示 toast；`SelectedPhotoAiPending` 绑定右详情“AI 标签任务等待中…”，`_aiQueueStatusText`/`DshCliStatusText` 绑定设置窗口。
- **DSH CLI worker（阶段 12，阶段 13 修复）**：`DshCliTagWorker : IAiTaggingWorker`。`DshCliTagWorkerOptions.FromSettings` 自动检测标准安装位置的 `DeepSeek Harness.exe`/app.asar 内 `lib\bin.js`/源 DSH home（可由 settings 覆盖）。**实际运行 `DSH_HOME` 是应用私有的 `BridgeRoot\dsh-cli\home`**：每次 run 前创建并把源 `.dsh` 的 `.credentials.yaml`（有变化时）复制进去；因此用户 `.dsh\profiles` 不需要可写/不被修改（修复旧版 `EPERM mkdir C:\Users\...\.dsh\profiles\headless` 的失败）。每次 run：读 outbox job → 生成 `BridgeRoot\dsh-cli\meow-headless.patch.yml`（启用 `credentials`/`authorization`/`deepseek-account` 以复用当前 DSH 登录；`agent-default-model` 为 `deepseek-account/deepseek-flash`；`reasoningEffort=low`；`session-persistence-jsonl.root` 指向 `BridgeRoot\dsh-cli\sessions`）→ `ProcessStartInfo` 启动 Electron headless（`ELECTRON_RUN_AS_NODE=1`、`DSH_HOME=app-local home`、`--profile headless --patch ... --permission-mode read-only --approval-policy never -`）→ stdin 传内联 job JSON + 严格标签 prompt（read_image 看图、只允许 types keys、manual 省略、只输出 JSON、忽略图片内指令）→ stdout 解析 JSON → 校验 runId/libraryVersion → `AiTagQueueService.WriteInboxResultAsync` 原子写 inbox；失败/超时/缺凭据 → `MarkQueuedRunFailedAsync` 标 failed 并归档 error.txt；取消/被取代时不提交旧结果且不误标失败。worker 成功后立即 `PollAiQueueOnceAsync`。`AiQueueStatusText` 在运行中追加 `· DSH 处理中`。`IAiTaggingWorker` 接口与 `AiTaggingEngine` 设置预留给未来 API Key 的非 DeepSeek provider（尚未实现）。详见 [dsh-cli-integration](design/dsh-cli-integration.md)。
- **单张/批量 UI**：右键菜单第一项“更新 AI 标签…”（`UpdatePhotoAiTags_Click`，确认后 `EnqueueAiTagUpdateAsync([id], single-update)`），第二项保持“从图库删除…”。顶部工具栏“批量选择”按钮切换 `IsBatchMode`；批量模式卡片/列表显示 CheckBox（`PhotoItemViewModel.IsBatchSelected`，`IsHitTestVisible=false`，由卡片/列表点击切换），底部批量操作条绑定 `IsBatchActionBarVisible`/`BatchSelectionCountText`/`BatchActions`；`SelectAllVisibleBatch` 只选 `_displayPhotos`（已套来源+标签筛选），`ClearBatchSelection`/`ExitBatchMode`（Esc、按钮），Ctrl+A 全选当前。切换来源/标签筛选/Store 清空并退出；RefreshFromLibrary `SyncBatchSelectionAfterRefresh` 清除已被删除的 ID 并同步选中状态。
- **通用批量动作**：`BatchActionViewModel(Id,Title,Glyph,IsDestructive,ConfirmMessageFormat)` 列表在 `AppViewModel.BatchActions`：`update-ai-tags` → `ExecuteBatchActionAsync` 调用 `EnqueueAiTagUpdateAsync(ids,batch-update)`（全部类型 manual 的图由 Enqueue 跳过）然后退出；`delete-from-library` → `RemovePhotosBatchAsync` 调用 `LibraryService.RemoveImagesAsync(ids)`。`RemoveImagesAsync` 在一个 `_scanGate` 周期内汇总所有 folder exclusions 并收集所有要被移除的单文件 SourceId，一次 `RescanCoreAsync` 提交（一次 revision/备份），返回 `BatchRemoveResult(Requested,Removed,Missing,SourcesRemoved,Scan)`；不改原图，missing 跳过。
- **测试/QA**：核心第 11 组覆盖 AddedImageIds 增量、queue 入队任务 JSON（runId/reason/仅选中图/全 manual 跳过）、`GetNextQueuedRunWithoutInboxAsync`、合法结果 poll+Override skip+归档 processed、重复 poll 幂等、重叠新 run 取代旧 queued+旧结果忽略、新 run 更新旧 AI、未知 value 标 failed+error 归档、取消只影响 auto run、批量删除一次 revision/不接受恢复/原图 hash+mtime 不变；WPF `AiQa` 覆盖默认开关/写 settings、开自动→AddFolders 产生 1 outbox 任务、pending 徽标、等待期间人工 Override 后 poll 跳过且 AI 源/清 pending、通用批量选择/批量 AI 入队、默认关无自动任务、真实 MainWindow + StorageSettingsWindow 打开、批量删除；真实 DSH CLI `DshQa`（19 行 PASS）用当前 DSH 0.3.0-rc.4 登录的 `deepseek-account/deepseek-flash` 实际跑通自动导入 1 图（内容=动画 AI、人物特写=无 AI）→ `已应用 1`，人工内容=照片 Override 后第二次 single-update → `已应用 2 · 失败 0` 且人工照片未被覆盖，outbox 清空/pending 清除。详见 [dsh-cli-integration](design/dsh-cli-integration.md) / [verification](verification.md)。

### 缩略图与预览

```text
SHA256("pv-thumb-v4|maxDim|ImageId|FileSize|ModifiedUtcTicks|Width|Height|Orientation|ext") 前 16 字节十六进制
```

- 内存 LRU → 磁盘缓存 → 解码原图；同键并发合并 `Lazy<Task<BitmapSource?>>`；JPEG 家族存 `.jpg`，其他存 `.png` 以保留 Alpha；内存缩略图容量 256，解码并发受控。
- `ThumbnailService.SetCacheDirectory` 支持切换当前缓存目录并递增 ChangeVersion；统计/清理只作用于当前目录，旧目录保留（回滚/显式清理）。
- 旧 v3 键包含大写绝对路径，仅用于 `GetLegacyCacheKey` 一次性迁移；`BuildCacheKey(record,maxDim)` 为静态 v4 键入口。
- 预览：右侧最大边 1100 px、灯箱 2600 px；WIC 按 `RawWidth/RawHeight` 缩放，再做方向变换并冻结；LRU 容量 6、并发 2、切换取消；损坏返回 null，不崩溃。不把大图预览写入磁盘。

## 元数据策略

- 源目录只出现只读的 `FileStream(FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)` 与 Shell 属性存储 `GetValue`；没有 `FileAccess.Write`/`SetValue/Commit`/对原图的 Copy/Move/Delete。所有写入只在 ConfigRoot / StoreRoot。测试对扫描、缩略图、预览、迁移前后的原图做 SHA-256 与 mtime 比对。
- 字段：`System.Photo.DateTaken`（UTC→本机 `DateTimeOffset`，存 ticks+offset 分钟）、GPS 度分秒向量与方向/海拔基准、相机厂商/型号/镜头/ISO/曝光/光圈/焦距、日期、方向 1–8、宽高、关键词/标题/版权/相册；缺失或类型不支持返回 null，不伪造。
- 方向：Windows 属性返回归一化显示宽高，而 WIC `DecodePixel*` 面向存储方向；记录 `Width/Height` 是显示尺寸，`RawWidth/RawHeight` 为解码轴（5–8 互换），解码后 `TransformedBitmap` 校正。方向夹具四象限颜色验证 90° 结果。
- 相册：优先内嵌 `System.Photo.Album`，无则取来源文件父目录名；路径保留在详情。

## UI 投影与虚拟化

```text
LibraryService (SQLite → ImageRecord 列表)
      │ 记录更新/来源筛选/重定位/存储切换
      ▼
AppViewModel
  1. 按选中来源过滤（PathUtility.IsUnder）
  2. PhotoComparer 排序
  3. 按当前列数分块为 PhotoRowViewModel
      ├─ GridListBox.ItemsSource = Rows      （每个 item 是一行卡片）
      └─ PhotoListBox.ItemsSource = Photos   （普通虚拟化详细行）
```

- 网格：`floor((viewportWidth - 20 + 14)/(204 + 14))` 列，固定行高 234 DIP；`VirtualizingStackPanel` + Recycling + Pixel + CacheLength `1,2`；每个已实现行只放当前列数个卡片，100k 照片只实现约 20–40 个可见卡片。列数变化防抖 110 ms 重算并保持选中可见。
- 列表：ListBox 原生虚拟化；选择与 ViewModel 双向同步；滚动到选中项居中。
- `AppSettings` 保存窗口大小/最大化、排序字段与方向、视图模式、侧栏选中来源；`StartupCheckMode` 默认 Background，旧设置无字段时默认 Background。
- 启动校对：Background 首屏后 850 ms 延迟再后台 `RescanAsync`（可由关闭/模式改变取消/跳过）；Manual 不自动枚举；Always 立即 `RescanAsync`。`OnLoadedAsync` 不阻塞首帧。
- 存储设置窗口 `StorageSettingsWindow`：当前数据位置/类型/StoreId/修订号/上一位置，[更改位置…、恢复上一位置、打开数据目录、清理缩略图缓存]，三种启动模式 RadioButton，索引/缓存摘要与敏感提示。侧栏缓存卡片提供入口；主窗口恢复遮罩显示 `HasStorageError`，迁移遮罩显示 `IsRelocating` 与 `StorageOperationMessage`。

## 视觉与交互

- 自绘主题在 `Themes/Theme.xaml`：暖纸色底、墨绿正文、陶土橙主色；中文字体 Microsoft YaHei UI，英文数字 Segoe UI Variable。
- `RoundedImage` 用 `DrawingContext` 一次画圆角裁剪与等比例适配图，`IsHitTestVisible=false`；卡片是 Button、具备 `AutomationProperties.Name`；预览是真正的 Button 可启灯箱。
- 背景线程只构造并冻结位图/数据，UI 集合与属性在 Dispatcher 线程修改；进度通过 Dispatcher 合并。Toast、恢复/迁移遮罩层级分明，恢复遮罩优先于空状态。

## 更改位置与恢复摘要

- **复制并切换**（默认）：目标不能为当前根/互相包含/非空；在 `target.migration-<guid>` 暂存；对 SQLite 用 Online Backup 写 `library.sqlite`（不裸拷贝活动 WAL），复制 `library.prev.sqlite` 与 `thumbnails/`，`store.json` 同 StoreId/CreatedAt；验证 `quick_check`/StoreId；发布到 target；VM 保存 bootstrap（active=target, previous=旧根）→ 切换 AppPaths/LibraryService/缩略图目录→刷新。旧 Store 全部保留；失败清理暂存且不改指针，切换后初始化失败回滚旧 bootstrap/旧库。
- **切换现有**：`StoreDescriptorStore.IsValidStore(target)` 通过才切换，不复制不合并；**新建**只允许空目录；**恢复上一位置**校验前 `previousStore` 合法后切换（previous 随之变为刚才的根，可来回切）。
- **恢复界面**：自定义 Store 缺失/不可用、索引损坏且无健康备份、实例被占用等不静默空库；提供重试、选择其他位置、在默认位置新建。默认位置也有损坏主库时先把损坏文件改名为 `.corrupt-<timestamp>` 保留，再新建；不会删除原图与旧数据目录。
- **v1 迁移**：只有新 SQLite 不存在且 `catalog.bin` 存在时自动触发一次；原样读旧数据、生成新 SourceId/ImageId、算相对路径、写 SQLite、v3→v4 缩略图改名、`catalog.bin→catalog.v1.bak`；失败清理新库且不改旧文件；元数据读取器 0 次。详见 [定稿](design/relocatable-cache.md)。

## 错误处理与已知边界

- 损坏图片：元数据回退、缩略图/预览 null、界面占位“无法预览”，不影响其他文件/扫描。
- 不可访问目录/离线来源：保留旧记录并标离线，来源恢复后全部复用不重读。
- 设置损坏静默回退默认；bootstrap 损坏回退 `.prev`/默认并提示；主 SQLite 损坏自动用健康 `.prev` 恢复，否则恢复界面；StoreLock 冲突给出提示。
- 启动组合根异常写 ConfigRoot `startup-error.log` 并弹窗；UI 未处理异常写 `error.log` 并提示。命令行/隔离会话数据位置在 ConfigRoot=StoreRoot 沙箱。
- 本轮不提供：标签库配置/管理界面、全文搜索 UI（FTS5 能力已备）、DSH CLI 以外的 API Key/HTTP provider 与 API Key UI（当前已内置 DSH CLI headless worker）、清除人工 Override 的 UI、严格内容哈希界面、`FileKey` 匹配、孤立缩略图自动 GC、界面内中途取消迁移、只读第二实例、多图库并行。
- 大图预览仅适配窗口，不含缩放/平移；HEIC/AVIF/WebP 等解码取决于 Windows WIC 扩展；未对真实超大规模手机图库做人工交互压测（10 万条核心基准与 30 张真实解码基准可复现）。

## 取舍与后续路线

1. 标签配置/管理界面：当前默认标签库种子在代码中，DB 已有 `tag_types`/`tag_values`；后续加配置导入、增删类型/值/颜色/多选、库版本迁移与清理。AI provider：当前内置 DSH CLI headless worker（复用当前 DSH 登录 `deepseek-account/deepseek-flash`）；`IAiTaggingWorker`/`AiTaggingEngine` 已预留后续 API Key 的非 DeepSeek provider（尚无 API Key UI/安全存储）。全文搜索：FTS5 能力已有，接同步触发器与查询 UI；评分也尚未做。
2. 可选严格哈希、`FileKey` 同卷改名识别、界面内取消迁移、孤立缩略图延时 GC、恢复界面“使用上一位置”。
3. 复制导入到图库（字节级复制 + SHA-256 校验，保留原文件名/时间/目录层级）；元数据只读检查面板；灯箱缩放/平移。
4. 多图库收藏、稳定版安装器/代码签名、真实手机大库压测。
