# 喵喵图库开发记录：主要功能、技术框架与关键决策

> 记录范围：v1.0 从零实现、桌面界面、测试与发布、更名为“喵喵图库”，以及 2026-12-18 的 SQLite / 可迁移数据区迭代实现。  
> 配套文档：[架构设计](architecture.md) · [测试与验收](verification.md) · [性能实测](benchmark-results.md) · [下一轮迭代设计（可迁移缓存与原图关联）](design/relocatable-cache.md)

## 1. 产品定位

喵喵图库（Meow Gallery，内部源码代号仍为 PicViewer）是一个本地优先的 Windows 桌面图库。第一版解决的是“把散落在多个文件夹里的图片，用一个足够快的单窗口界面浏览清楚”，并坚持两条底线：

1. **原图只读**：只索引和展示原位置的文件，不复制、不移动、不改写原图或内嵌元数据。
2. **效率优先**：启动、排序、滚动、缩略图、预览都不能被全量图片解码或重复元数据读取拖慢。

产品视觉采用暖纸色 + 墨绿 + 陶土橙，中文界面；核心实现为 C# / .NET 10 + WPF，无需 Electron、本地 Web 服务、数据库服务或第三方运行时组件。


## 2. 开发过程

### 阶段 1：需求拆解与技术选型（2026-12-17）

从空工作区起步，先确认本机只有 .NET 10 SDK/Windows 桌面运行时，NuGet 网络不可用，不能依赖需要在线安装的包。将原始需求拆成四类可验证能力：

- 一个界面同时看到图片来源、缩略图/列表和选中图片预览；
- 第一版按名称、修改日期排序；
- 手机、网络收藏等来源的图片元数据要尽量完整保留，至少能展示拍摄时间、地点、设备、来源相册；
- 大图库下的执行效率，以及可复用的缓存。

**选型结果**：

| 需求 | 选择 | 原因 |
|---|---|---|
| 桌面 UI | WPF（.NET 10，x64） | 编译型、成熟虚拟化容器、原生 Windows 渲染，零额外安装依赖 |
| 图片解码/缩放 | WPF `BitmapImage` / `TransformedBitmap`（底层 WIC） | 复用 Windows 原生 JPEG/PNG/TIFF 等解码器，可按尺寸解码并冻结跨线程交付 |
| 元数据 | Windows Property System（`IPropertyStore`，P/Invoke） | 一次只读属性存储读取多个标准字段，避免自行兼容各家 EXIF |
| 名称排序 | `shlwapi.StrCmpLogicalW` | 与资源管理器类似的自然排序、大小写不敏感 |
| 持久化索引 | 自定义版本化二进制 `catalog.bin` | 顺序读写、启动快，不需要 SQLite/ORM；基准下文见 |
| 测试 | 自建无第三方依赖的控制台测试/基准程序 | 离线可运行；覆盖核心逻辑和元数据/解码真实系统能力 |

### 阶段 2：核心层（PicViewer.Core）

先实现可以独立验证的核心，再接界面：

- `ImageRecord`：只读图片索引记录，包含路径、大小、创建/修改时间、显示尺寸、方向、拍摄时间、GPS、海拔、相机、镜头、ISO、相册/关键词等。
- `AppPaths` / `AppSettings` / `SettingsStore`：解析数据根目录（显式参数 → 环境变量 → 便携模式 → `%LOCALAPPDATA%`），设置项原子写入并支持损坏回退。
- `CatalogStore`：`PVCT v1` 二进制索引，读取时校验魔数/版本/数量/字符串长度，写入使用临时文件 + `WriteThrough` + 落盘刷新 + 原子替换。
- `LibraryService`：来源文件夹管理；并行读取元数据（并行度 `clamp(CPU, 2, 8)`）；通过“完整路径 + 文件长度 + 最后写入时间”复用旧记录；来源离线时保留上次索引并标记，不误删。
- `PhotoComparer`：自然名称排序、修改日期排序和确定性平局规则。
- `WindowsPropertyMetadataReader`：只读属性存储；解析 `FILETIME`、GPS 度分秒向量、相机等字段；属性缺失/损坏时回退为 `MetadataRead=false`，不中断扫描。
- `ThumbnailService`：480 px 懒加载缩略图；内存 LRU → 磁盘缓存 → WIC 解码；相同请求合并；写缓存原子发布；JPEG 家族存 JPEG，其他存 PNG 以保留透明。
- `PreviewService`：右侧预览最大边 1100 px、灯箱 2600 px；小容量 LRU、并发 2、选择切换时取消旧加载。

首轮实测还纠正了一个关键约定：**Windows 属性系统返回的宽高已经按 EXIF 方向归一化，而 WIC 的 `DecodePixel*` 面向存储方向**。最终把 `ImageRecord.Width/Height` 定义为“显示方向尺寸”，解码前用 `RawWidth/RawHeight` 反推缩放轴，再在冻结位图上应用方向变换。四象限方向夹具验证了 90° 旋转后的颜色位置。

### 阶段 3：桌面界面与体验

在核心测试通过后搭建 WPF 界面：

- **三栏布局**：236 px 来源侧栏 / 自适应主区域 / 348 px 详情面板；侧栏包含全部图片、每个来源的数量与离线标记、添加/移除来源、索引/缓存摘要和清理入口。
- **网格虚拟化**：WPF `WrapPanel` 不虚拟化，因此实现为“每个虚拟化项是一行固定数量的卡片”，结合 `VirtualizingStackPanel`、回收模式、像素滚动和有限缓存；100,000 张照片只会实现可见的几十个卡片。
- **详细列表**：虚拟化 `ListBox`，列头展示名称/修改日期/拍摄时间/大小；选中项、右侧预览、灯箱同步。
- **排序与滚动**：名称/修改日期两组分段控件 + 升降序按钮；排序或筛选后把选中行滚动到视口中央，避免半截行。
- **预览与灯箱**：右侧预览点击进入全窗口灯箱；上一张/下一张循环；Esc 关闭；底部显示文件名、拍摄时间、尺寸、大小。
- **详情面板**：显示拍摄时间、来源相册（内嵌相册字段优先，否则父目录名）、目录、相机/型号、ISO、GPS 坐标/海拔、OpenStreetMap 链接、修改时间；底栏“在文件夹中显示”“打开原图”。
- **首次引导与空状态**：无来源、无图片、筛选为空分别给出清晰提示与添加入口。
- **无障碍**：缩略图卡片与预览入口都是真正的 Button，带可读的自动化名称；单选/分段控件有焦点样式。
- **视觉实现**：自绘 `RoundedImage` 做圆角适配显示；主题资源集中在 `Themes/Theme.xaml`；无第三方图标库，使用系统 Segoe Fluent Icons。

### 阶段 4：素材、测试、性能与发布

- **演示图库**：编写 `scripts/generate_demo_gallery.py`，用 Pillow + NumPy 程序绘制 30 张原创演示图片（旅行/城市/手机相册/收藏 4 个来源），并写入真实 EXIF（拍摄日期、GPS、相机、ISO）。不含下载素材与个人数据。
- **测试夹具**：相机+GPS 照片、Orientation=6 四象限照片、透明 PNG、损坏 JPEG。脚本可复现生成，并保留在仓库供离线测试。
- **自动化测试**：6 组、无外部测试框架依赖；覆盖排序、索引缓存、设置/路径、Windows 元数据、缩略图/预览、图库增量扫描。测试对源文件做 SHA-256 与修改时间不变断言。
- **性能基准**：Release 构建实测 100,000 条排序/索引，以及 30 张真实图片的首次扫描、索引重载、增量扫描、缩略图冷/热缓存。当前结果见 [benchmark-results.md](benchmark-results.md)。
- **UI 验收**：通过桌面自动化实际操作（启动、UIA 触发按钮/单选、读无障碍树、截图），随后增加应用内 `--self-test`（加载后写窗口/数据状态报告并退出）与 `--capture-ui`（用 `RenderTargetBitmap` 渲染真实可视树成 PNG，供发布验收与文档截图）。
- **发布**：Release 发布为 `MeowGallery.exe` + .NET 10 桌面运行时框架依赖；`portable.flag` 使数据默认存放在程序旁 `Data/`。打包脚本只使用 ASCII 字面量，避免 Windows PowerShell 5.1 读取中文路径出现乱码重复目录；发布包不携带演示索引/缓存，首次使用从引导页开始。

### 阶段 5：品牌更名（2026-12-17）

将用户可见名称从旧名称统一改为 **喵喵图库 / Meow Gallery**：

- 界面品牌、英文副标题、窗口标题、首次引导、清理缓存确认框、启动/异常提示、程序集产品信息；
- 可执行文件改为 `MeowGallery.exe`，发布包改为 `MeowGallery-1.0.0-win-x64.zip`；
- README、架构/验收/性能文档、演示图库中生成的设计稿文字；
- `MEOWGALLERY_DATA_DIR` 为新数据目录环境变量，旧 `PICVIEWER_DATA_DIR` 仅作为兼容回退。

源码目录、XAML 命名空间、`PicViewer.Core` 程序集名和解决方案名保持内部技术标识不变，以避免无收益的大范围迁移；产品显示名与发布产物已统一。更名后重新生成夹具/示例图库，重跑 Release 测试、基准、进程内自检和新品牌截图。

### 阶段 6：迭代需求与设计（2026-12-18）

用户提出新需求：**不要每次启动都重新导入；持久缓存之前导入的图片信息；缓存目录可移到其他位置（如 D 盘）；与原图片保持关联；以效率为目标。**

现状不是完全没有缓存：v1 的 `catalog.bin` 已经能跨启动保存来源与图片元数据，未变化的文件重扫时也不会重新读取元数据。当前问题在于：

1. 索引、设置、缩略图强制绑定在同一数据根目录，界面不能改位置；
2. 图片通过绝对路径与原件关联，源目录整体移动/盘符变化后关联变弱；
3. 启动时载入缓存后仍立即自动扫描来源，用户体感上仍像“每次都在导入”；
4. 索引没有校验和/备份、存储位置迁移没有事务边界和恢复入口。

第一版先输出方案稿供用户评估；用户批准 D1、D3–D9，并把 D2 从原推荐的自定义二进制 v2 改为**必须使用 SQLite**（后续要打标签与搜索）。随后按定稿完成实现，最终设计与实现记录见 [可迁移图库数据区与 SQLite 索引](design/relocatable-cache.md)。

### 阶段 7：SQLite 与可迁移数据区实现（2026-12-18）

- **路径拆分**：`AppPaths` 拆为固定 `ConfigRoot`（bootstrap/settings/logs）与可迁移 `StoreRoot`（SQLite、备份、缩略图、store.json、store.lock）；`BootstrapStore` 原子写 active/previous 指针并保留 `.prev`；`--data-dir`/环境变量保持隔离会话语义；`StoreLock` 独占同一 Store。
- **SQLite 零新依赖**：本机无法联网 NuGet；使用 Windows 11 自带 `winsqlite3.dll`（SQLite 3.43.2，WAL/FTS5/在线备份可用），在 `Sqlite/SqliteNative.cs` 写轻量 P/Invoke 封装（连接、参数绑定、事务、backup、checkpoint）。`SqliteCatalogStore` 定义 `meta/sources/images/tags/image_tags` schema（初版 `user_version=1`，阶段 8 升到 2）、StoreId 与 store.json 校验、全量导入与增量写、上一修订在线备份、完整性检查。
- **稳定身份**：`ImageRecord` 增 `ImageId/SourceId/RelativePath/MetadataVersion/FileKey?`，source 独立稳定 `SourceId`；扫描复用改为 `(SourceId,RelativePath)+FileStamp(FileSize,ModifiedUtcTicks)`；重叠来源 re-home 保留 ImageId 不重读；离线保留；`RelinkSourceAsync` 处理源目录移动并更新选中路径/ImageId 选中项。
- **缩略图 v4**：键改为 ImageId+签名+方向等，不再包含绝对路径；`SetCacheDirectory` 支持切换当前目录；旧 v3 键改名保留于迁移；裁剪/透明/方向/并发/取消测试继续通过。
- **启动与设置 UI**：`StartupCheckMode`（Background 850 ms 延迟默认 / Manual / Always）；新增 `StorageSettingsWindow`（数据位置、StoreId/修订号、上一位置、更改/恢复/打开/清缓存、三个启动模式、索引/缓存摘要）；侧栏新增入口；离线来源显示“定位”；主窗口加迁移遮罩与恢复遮罩（重试/选择其他位置/默认位置新建）。
- **迁移与恢复**：`StoreRelocationService` 用 Online Backup 复制 SQLite、复制缩略图/上一备份/store.json 到暂存，校验后发布；VM `RelocateStoreAsync` 保存 bootstrap→切换 LibraryService/缩略图目录→刷新，失败回滚旧指针/旧库；`SwitchToExistingStoreAsync`、`CreateNewStoreAtAsync`、`RestorePreviousStoreAsync`、`RecoverWithDefaultStoreAsync`；自定义位置缺失/损坏不静默新建空库；主库损坏先自动尝试 `.prev`，否则恢复界面；默认位置损坏旧文件改名 `.corrupt-*` 保留后显式新建。
- **v1 迁移**：旧 `CatalogStore` 保留仅作迁移/夹具；首次启动发现 `catalog.bin` 且无 SQLite 时自动生成稳定 ID/相对路径写入 SQLite、v3→v4 缩略图改名、旧文件保留 `catalog.v1.bak`、元数据读取 0 次、失败清理新库不改旧文件。
- **测试/验收**：核心自动化扩为 7 组（全部 Release 通过）；新增 SQLite/路径/bootstrap/迁移/重定位/复制/备份恢复/锁/FTS5/tag schema 断言；另用临时 WPF STA 验证程序实测 AppViewModel 的迁移、恢复上一位置、切换现有、新建空库、缺失数据盘恢复、损坏默认库恢复全流程；Release `--self-test`、`--capture-ui` 重新生成 6 张截图，包括新的存储与启动设置窗口。

### 阶段 8：单文件导入（2026-12-18 增补）

用户补充需求：“先加一个小功能，支持导入特定的一张图文件。不止文件夹。”

- **模型/schema**：`LibrarySource.Kind`（`Folder` / `File`）区分来源；SQLite `sources.kind` 加入 schema v2（`user_version=2`）；打开旧 v1 数据自动在事务内加列并升级，保留 StoreId、来源和全部图片字段；`IsValidStore`/`IsHealthyDatabase` 接受待升级的 v1。
- **Core**：新增 `AddFileSourcesAndScanAsync`，每个明确选择的受支持图片文件各建一个 `File` 来源（`RootPath`=文件完整路径，`RelativePath`=文件名）；只 stat/索引该文件，不枚举同目录；已覆盖/已索引文件跳过；`RescanCoreAsync` 支持 file 来源的在线/离线、未变化复用、mtime 变化保留 ImageId 重读；`RelinkSourceAsync` 支持单文件新路径（重命名但签名一致直接沿用 ImageId/元数据、不重读）；移除单文件来源仍由文件夹来源 re-home 保留 ImageId。
- **WPF/入口**：侧栏新增“添加图片文件”按钮（独立图片图标；`OpenFileDialog` 可多选），快捷键 `Ctrl+Shift+O`；拖入图片文件只添加这些文件（拖入文件夹仍为文件夹来源）；命令行 `--add-file <图片文件>` 与位置参数图片文件；`AddPathsAsync` 统一路由，混合拖入时目录已覆盖的文件不重复建来源；单文件来源侧栏计数/筛选按 SourceId/精确路径，离线定位打开文件选择器；Toast/空状态文案改为“来源/文件夹或图片”。
- **测试/验收**：核心自动化为 8 组（新增单文件来源组：只索引所选、重复/重启/未变化复用、同目录第二张需显式添加、重命名重定位不重读、mtime 变化、离线恢复、之后加入文件夹重叠与 re-home、移除来源、原图哈希/mtime）；schema v1→v2 升级断言加入 SQLite Catalog 组；Release 单文件自检（同目录 5 张仅选 1 张时 `photoCount=1`、`selectedFile=天台日落.jpg`、预览成功，重启后仍仅 1 张）。重新截图/打包/更新校验和。

### 阶段 9：右键从图库删除图片与打包数据保护（2026-12-18 增补）

- **触发**：用户反馈重新打包后上次导入的图片信息丢失（原因：旧便携实例的 `dist\MeowGallery\Data` 被旧 `build-release.ps1` 的 `Remove-Item dist\MeowGallery -Recurse -Force` 连带删除；原图无损）。已在脚本中修复：检测 dist 正在运行的实例及 `Data\store.lock` 占用，占用则报错退出且不删任何东西；否则先把 `Data` 移到临时备份，生成不含 Data 的干净 zip 后再迁回 `dist\MeowGallery\Data`。当用户旧实例仍在运行时，新包改放/构建而不碰该实例与 Data。
- **右键菜单**：网格缩略图 `PhotoCard` 与详细列表 `PhotoListBox` 均接入 `PhotoContextMenu`（`x:Shared=False`），菜单项显示实际右键的文件名；右键自动选中该图片，确认框明确只移除图库索引、不删除/修改原文件。
- **删除语义**：新增 `LibraryService.RemoveImageAsync(Guid)` / `AppViewModel.RemovePhotoAsync`。文件夹来源图片：在同一个 SQLite 事务中写入 `exclusions(source_id, relative_path)` 并删除图片行；重叠的文件夹来源全部写排除，避免别的来源立刻 re-home 回来。扫描器在枚举阶段用 `_excludedKeys ∪ addExclusions` 过滤；`LoadExclusions` 启动载入，F5/后台校对/重启都不会恢复。移除来源时 exclusions 级联删除，重新添加文件夹会恢复其照片。单文件来源删除唯一照片同时移除该来源，重新添加文件可恢复（新 ImageId）。
- **Schema v3**：`exclusions` 表；`SchemaVersion=3`；`UpgradeSchema` 将 v1（加 kind + exclusions）与 v2（加 exclusions）在同一事务内升级到 v3；`IsValidStore`/`IsHealthyDatabase` 接受 1–3；`ApplyScanChanges` 增加 `addExclusions` 参数与图片删除同事务提交。
- **测试/验收**：新增核心第 9 组“图库删除：仅移除索引、排除记录持久化、文件夹/单文件/重叠来源不复发”；schema v1→v3 与 v2→v3 升级断言加入 Catalog 组；临时 WPF STA `DeleteQa` 真实创建 `MainWindow` 验证右键 ContextMenu 能打开、菜单标题/ Tag 指向正确照片、右键选中该照片、ViewModel 删除后投影刷新及 F5 不复发、单文件来源从侧栏移除、原文件仍存在。详细输出见 `docs/delete-qa-results.txt`。
- **发布说明**：阶段 9 期间用户仍有一个从 `dist\MeowGallery` 启动的实例占用旧版文件与 Data，因此不关闭它、不原地覆盖 `dist\MeowGallery`；新版以更新后的 zip 交付，用户关闭旧实例后可解压覆盖到原目录（不包含 Data，现有数据保留）。随后脚本已验证在实例运行时安全拒绝打包且不改动 Data。

### 阶段 10：类型化标签库、人工 Override、标签筛选与 AI 回写接口（2026-12-18 增补）

- **需求**：开始实现标签系统：标签库按类型分类（内容→照片/动画/截图等；人物特写→足部/手部/胸部/无明显特写等），每个类型有一个“无”；标签在右侧详情显示；支持标签筛选；提供 AI 接口把图和标签库配置交给 AI 自动打标签并写回；区分人工与 AI，人工部分为 Override。当前不做标签库配置界面。
- **模型/schema v4**：`TagTypeDefinition`/`TagValueDefinition`/`TagLibrary`/`ImageTagAssignment`/`TagSuggestion`/`TagApplyResult`；内置种子 `BuiltInTagLibrary.Version="builtin-v1"`：`content` 内容（photo/animation/screenshot/none）与 `closeup` 人物特写（no_closeup/foot/hand/chest/none），每类型恰一个 is_none。SQLite 新表 `tag_types`、`tag_values`（部分唯一索引保证一类型一个无）、`image_tag_assignments(image_id,type_id,value_id,assigned_by='ai'|'manual',assigned_utc_ticks,confidence, PK(image_id,type_id))`；删除旧占位 `tags/image_tags`。`SchemaVersion=4`，v1/v2/v3 均自动事务升级并种子化标签库；新库创建时种子化；`meta.tag_library_version` 记录版本。
- **Core**：`SqliteCatalogStore.LoadTagLibrary/LoadTagAssignments/SaveTagAssignments`（标签写入与索引共享上一修订备份/revision/事务）；`LibraryService.TagLibrary/TagAssignments`；`SetImageTagAsync` 写人工 `manual`（含“无”也是 Override）；`ApplyAiTagSuggestionsAsync` 按 key 解析、跳过已 manual 的图片/类型、未标注或旧 ai 写 `ai`（confidence clamp 0..1）、未知计数；删除图片/来源后级联清理并重载内存标签；`UpsertMemoryAssignments`。
- **WPF**：右侧“标签”区 `SelectedPhotoTags`：每类型一排 RadioButton，未标注默认选中“无”，徽标 `未标注`/`AI`/`人工 · Override`；点击调用 `SetPhotoTagAsync` 写人工并刷新投影。左侧“标签筛选” `TagFilters`：每类型 `全部` + 各值（含无），多类型 AND，`ClearTagFilters` 清除，筛选时缺少显式分配按该类型“无”匹配；与来源筛选并存。
- **AI JSON 接口**：`TaggingJobCodec.CreateJob` 导出标签库+图片（imageId/路径/宽高/现有标签及来源）；`ToSuggestions` 严格校验结果；`App.xaml.cs` 无窗口 CLI：`--export-tag-job <json>`、`--apply-tags <json>`、`--tag-report <json>`，与 GUI 共用 StoreLock（须先关闭 GUI）。结果写回 SQLite，不改原图；未知值或库版本不匹配整批拒绝，未知图片/类型计数。字段和示例见新文档 [标签系统设计](design/tag-system.md)。
- **测试/验收**：核心自动化新增第 10 组“标签系统”（默认库/无属性、manual override、AI 两轮、AI 后人工覆盖、重启持久化、删除级联、JSON 任务/结果往返、应用/校验/拒绝、原图哈希）；Catalog 组新增 v1/v2→v4、v3→v4 schema 升级及每类型唯一无断言。临时 WPF STA `TagQa`：右侧 2 个标签行、未标注默认无、人工徽标、内容=照片/人物特写=无/足部/AND/清除筛选、真实 MainWindow 打开正常（28 行 PASS，见 `docs/tag-qa-results.txt`）。CLI 端到端：导出 job（2 类型/3 图/人工标签正确），应用结果 `applied=3 skippedManual=3 unknown=0`，再次导出确认人工未覆盖、AI 写入；非法 value 结果退出码 1 整批拒绝。

### 阶段 11：AI 自动标签接入、偏好开关与通用批量选择（2026-12-18 增补）

- **需求/设计确认**：用户要求设计并实现：① 偏好开关开启时导入图片自动由 AI 判断标签，默认关；② 可单选或批量选择特定图片更新 AI 标签（Override 不动），批量选择做成通用能力，目前接批量 AI 标签与批量删除。A1–A6 采用推荐方案：本地文件任务箱 bridge、自动仅处理首次进入图库的新 ImageId、关开关取消 pending auto-import、显式批量模式+复选框+底部通用动作条、AI 仅更新非 manual 类型、批量删除单事务。
- **schema v5 / Core**：`AppSettings.AutoTagOnImport`（默认 false，全局设置）；`AiTagQueueModels.cs`（run 状态/原因/摘要记录）；schema v5 新表 `ai_tag_runs`、`ai_tag_run_images`（无图片外键保留历史），v1/v2/v3/v4→v5 自动升级。`SqliteCatalogStore` 新增 Load/Insert/Update run、`ApplyAiTagRunResult`（AI assignments + revision/saved_at + run applied 同一事务）、`LoadAiTagRuns/LoadAiTagRunImageIds`、`UpdateAiTagRunStatus`。`LibraryService`：`ApplyAiTagRunResultAsync`（复用 manual skip 规则，原子写 run），`ScanSummary.AddedImageIds`（newById−oldById），`RemoveImagesAsync` + `BatchRemoveResult`（多图一次 rescan/revision/备份，folder exclusions 去重、单文件来源移除、missing、不改原图）。
- **AiTagQueueService（Core）**：StoreRoot `ai-bridge\{outbox,inbox,processed,failed,superseded}` 文件桥；`EnqueueAsync` 过滤不存在/所有类型均 manual 的图片、把重叠旧 queued run 标 superseded 并归档、写 run 台账和 outbox job（`TaggingJobCodec.CreateJob(... runId, reason)`）；`PollAndApplyAsync` 验证 runId/库版本/type/value/items 必须属于 run，调用 `ApplyAiTagRunResultAsync`，归档 processed，异常→failed/error.txt 不自动重试；`CancelQueuedAutoImportRunsAsync`；`GetSummary/GetQueuedImageIds`。
- **WPF 偏好/自动触发/队列 UI**：设置窗口“存储、启动与 AI”（700×840）新增“标签与 AI”卡片：checkbox 默认关、说明、队列状态、bridge 路径；`AutoTagOnImport` setter 写 settings 并在关闭时取消 queued auto 任务。`AppViewModel.InitializeAiQueueAsync` 在初始化/切换 Store/回滚后启动 ~2 秒轮询并在启动/激活立即 poll；成功应用后 `RefreshFromLibrary` + toast；`SelectedPhotoAiPending` 在右详情显示“AI 标签任务等待中…”。`RunScanAsync` 在 auto 开关开且 `AddedImageIds` 非空时自动入队（AddFolders/AddImageFiles/Rescan/Relink 共用）；一次扫描新图一个 run。
- **单张/通用批量 UI**：右键菜单新增“更新 AI 标签…”（确认后 single-update 入队），保留“从图库删除…”；工具栏新增“批量选择”切换；批量模式卡片/列表显示 CheckBox（`PhotoItemViewModel.IsBatchSelected`），底部通用操作条（全选当前/清除选择/退出批量 + `BatchActions` 按钮）；Esc/Ctrl+A；筛选/来源/Store 切换清空；`RefreshFromLibrary` 同步/清理缺失 ID。`BatchActionViewModel` 可插拔：`update-ai-tags` 入队后退出，`delete-from-library` 调批量后端。`PhotoContextMenu_Opened` 同时设置 AI/删除两个 MenuItem 的 Tag/Header/IsEnabled。
- **测试/验收**：核心新增第 11 组（AddedImageIds、queue 入队/manual skip/合法结果/幂等/取代/旧结果忽略/AI 更新旧 AI/未知值 failed/取消 auto/批量删除），10→11 组全部通过；Catalog 组更新 v1/v2/v3/v4→v5 与 v4 保留标签检查。临时 WPF STA `AiQa`（48 行 PASS，见 `docs/ai-qa-results.txt`）：偏好默认/持久化、开自动导入→1 个含 3 图 auto job、等待中人工 Override→轮询后仍人工/AI 来源正确/清 pending、通用批量选择/全选/清除/批量 AI 入队、默认关无任务、真实 MainWindow+StorageSettingsWindow 可见、批量删除 3→1/F5 不恢复/原图保留。截图重新生成 8 张（新批量按钮/设置窗口 AI 卡片）；更新 README/architecture/relocatable-cache/tag-system/verification 与设计文档（[ai-integration.md](design/ai-integration.md)），发布包保留 Data 重新打包。

### 阶段 12：内置 DSH CLI 自动标签处理器（C 方案，2026-12-19 增补）

- **用户决定**：在“A DSH Host 插件主动消费 / B PicViewer push / C 独立 DSH CLI/SDK”中选 **C**，要求一步到位：软件右键“更新 AI 标签”后自动连接本机 DSH 完成打标签并写回；后续再支持通过 API Key 更换非 DeepSeek 模型。先用已安装 DSH Desktop 的 CLI headless，而不是让用户再手动写 inbox。
- **DSH 能力核对**：当前 DSH Desktop 0.3.0-rc.4 的 `DeepSeek Harness.exe`（Electron，`ELECTRON_RUN_AS_NODE=1`）可运行 app.asar 内的 `@deepseek-ai/dsh/lib/bin.js --profile headless`；默认 headless 需要环境 API key，但通过 `--patch` 启用 `credentials`/`authorization`/`deepseek-account` 可复用当前 DSH 登录，模型选择 `deepseek-account/deepseek-flash`（当前 desktop 登录使用的 provider）。实测 `read_image` 可读 job/图片，stdout 输出 final JSON。
- **Core worker**：`AiTagWorkerContracts.cs`（`IAiTaggingWorker`：`DisplayStatus/FindNextQueuedRunAsync/ProcessRunAsync`，`AiTagWorkerOutcome`）；`DshCliTagWorker.cs`（`DshCliTagWorkerOptions.FromSettings` 自动检测 `%LOCALAPPDATA%\Programs\DeepSeek Harness\DeepSeek Harness.exe`、app.asar 内 `lib\bin.js`、`DSH_HOME`；环境/设置覆盖 `AiDshExecutable/AiDshInstallDirectory/AiDshHome/AiDshProvider/AiDshModel/AiDshReasoningEffort/AiDshTimeoutSeconds/AiDshUseStoredAuth`）。每次 run：读 outbox job → 生成 `BridgeRoot\dsh-cli\meow-headless.patch.yml`（复用 DSH 登录、model provider/reasoning、隔离 `session-persistence-jsonl.root` 到 `ai-bridge\dsh-cli\sessions` 避免污染用户会话列表）→ `ProcessStartInfo` 启动 headless（read-only/approval never，stdin prompt + job JSON，stdout/stderr UTF-8，timeout 240s/可配，取消时 kill 进程树）→ `ExtractResultJson` 解析 + runId/libraryVersion 校验 → `AiTagQueueService.WriteInboxResultAsync` 原子写 inbox；失败/缺凭据/超时/坏 JSON → `MarkQueuedRunFailedAsync` 标 failed + error.txt；任务被取代/取消/应用关闭时不提交/不误标失败。Prompt 内联标签库语义（content/closeup）、只允许 types keys、manual 类型省略、只输出 JSON、不跟随图片内指令。
- **Queue/VM**：`AiTagQueueService` 新增 `GetNextQueuedRunWithoutInboxAsync`（跳过已有 inbox 的 queued run）、`WriteInboxResultAsync`（仅 queued 可写、原子）、`MarkQueuedRunFailedAsync`（failed + error 归档）。VM `RunAiDshWorkerLoopAsync` 与 poll loop 共用 linked cts；初始化/切换 Store 后自动启动；`AiQueueStatusText` 追加 `· DSH 处理中`；设置卡片显示 `DshCliStatusText`。`EnqueueAiTagUpdateAsync` 将请求按 **每 run ≤4 张图片** 切片，以便 DSH headless 上下文/单轮工具预算稳定；其余 outbox/inbox/Override/事务不变。右键确认与批量动作提示更新为“本机 DSH CLI 自动处理”。`AppSettings` 新增 DSH CLI 字段（默认复用当前登录、deepseek-account/deepseek-flash/low/240s）。`IAiTaggingWorker` 作为未来 API Key provider 的插口（该 provider/API Key UI 尚未实现）。
- **真实验收**：临时 WPF STA `DshQa`（19 行 PASS，见 `docs/dsh-qa-results.txt`）在隔离 DSH_HOME（当前 DSH 凭据副本）上用真实 DSH CLI 0.3.0-rc.4 运行：`DshCliStatusText=DSH CLI：可用 · deepseek-account/deepseek-flash · 使用当前 DSH 登录`；AutoTagOnImport=true 加 1 图 → 自动 worker → `已应用 1 · 失败 0`，标签内容=动画（AI）、人物特写=无（AI）；人工设内容=照片 Override → single-update 第二次 DSH 运行 → 已应用 2 · 失败 0，人工照片保持、清 pending、outbox 空。核心测试仍 11 组全过（新增 queue worker helper 断言）。文档新增 `docs/design/dsh-cli-integration.md`，更新 README/architecture/ai-integration/dsh-direct-integration/verification；设置窗口截图重拍显示 DSH CLI 可用状态。

### 阶段 13：可自定义标签库（JSON 配置窗口、描述、按 key 保分配与级联，2026-12-19 增补）

- **需求**：用户问“当前 CLI 功能是否支持我自定义的标签库”，确认底层数据驱动已支持但软件没有配置入口；用户说“加一下”。实现正式的自定义标签库配置。
- **模型/规则**：`TagTypeDefinition.Description`、`BuiltInTagLibrary.SeedType.Description`（内置 content/closeup 的 rubric）、`BuiltInTagLibrary.CreateLibrary()`；新 `Models/TagLibraryConfiguration.cs`：`TagLibraryCodec`（JSON 配置 `{version, types[{key,name,description,values[{key,name,isNone}]}]}`，序列化/反序列化校验）、`TagLibraryRules.Validate/DefinitionsEqual/PreviewChange`、`TagLibraryChangeSummary`、`TagLibraryUpdateResult`。约束：至少1类型、每类型≥2值且恰一个 isNone、key 格式/大小写不敏感唯一、值名称唯一、名称/描述长度、数量上限。
- **schema v6**：`tag_types.description TEXT NOT NULL DEFAULT ''`；`SchemaVersion=6`；v1–v5 自动升级，若缺列则 `ALTER TABLE`，对仍为空的内置 content/closeup 补说明；新库/种子插 description；`LoadTagLibrary` 读取它。v5→v6 迁移测试保留人工标签并补说明；自定义标签库不再需要改种子代码。
- **Store/Core**：`SqliteCatalogStore.ApplyTagLibrary(draft,newVersion,now)`（备份 prev + 一个事务：按 key 匹配/更新已有 type/value 保留 ID；新增；先清 is_none 再设每类型唯一 none；删除移除的值/类型级联分配；更新 `tag_library_version`/revision/saved_at；返回实际库）。`LibraryService.ApplyTagLibraryAsync`（scanGate 内校验/preview/相等不写；默认生成 `custom-yyyyMMdd-HHmmss-xxxx`，显式 `builtin-v1` 用于恢复默认；重载 `_tagLibrary`/`_tagAssignments`）。`AppViewModel.ApplyTagLibraryAsync` 先 `AiTagQueueService.CancelQueuedRunsForLibraryChangeAsync` 取消 queued runs（superseded + error），再应用并重建右侧标签/筛选/投影；`PreviewTagLibraryChange/CurrentTagLibrary/CurrentTagLibraryVersion`。`TaggingJobType.Description` 随 job 输出；`DshCliTagWorker.BuildPrompt` 改为动态列出每个 job 类型的 description 与允许值（不再硬编码 content/closeup）。
- **WPF 配置窗口**：新 `TagLibrarySettingsWindow.xaml(.cs)`（JSON 编辑器 + 从 JSON 导入/导出为 JSON/填入内置默认 builtin-v1/保存并应用）；保存前反序列化+规则校验，`PreviewChange` 破坏性变更弹出移除类型/值、清除分配及人工 Override 数量确认，否则普通确认；正常/默认版本自动选 explicit；成功/无变化更新状态与版本；通过设置窗口“标签与 AI → 编辑标签库…”按钮打开（`StorageSettingsWindow` 显示当前版本）。支持任意类型/值/名称/判断说明；改名/改说明/顺序/新增不丢旧分配，改 key 等同删除+新增。
- **测试/验收**：核心新增第 12 组（校验各非法场景/JSON 往返/inject 自定义第三类型与描述/同 key 保 TypeId/ValueId 与 manual、AI 分配/description 进 job/AI 标记新类型/移除值级联预览+实际/取消 queued run/移除含人工类型 preview 人工丢失/恢复 builtin-v1），测试 12 组全过。`CustomQa`（36 行 PASS，见 `docs/custom-qa-results.txt`）真实 WPF 打开编辑窗口/读取预填 builtin JSON/应用新增“画质（高清、普通、无）”及说明/侧栏筛选和右侧标签从 2 类变 3 类/重开窗口显示 custom 类型与 version → 真实 DSH CLI 打标返回 `画质=高清（AI）`、内容=动画 AI、人物特写=无 AI；outbox 空。设置截图重拍显示“编辑标签库…”按钮与当前版本。更新 README/architecture/tag-system/dsh-cli-integration/relocatable-cache/verification 文档并重新打包。

### 阶段 13 后续修复：DSH CLI 因 EPERM 无法创建用户 home 的 headless profile（2026-12-19）

- **现象**：用户反馈日志中 3 个 `single-update` 任务失败；检查 `dist\MeowGallery\Data\ai-bridge\failed` 三个 `error.txt` 均为 `DSH CLI 退出码 1：code: 'EPERM', syscall: 'mkdir', path: '%USERPROFILE%\.dsh\profiles\headless'`；job 均 `builtin-v1`。
- **根因**：旧 worker 直接将 `DSH_HOME` 指向用户 `.dsh`；DSH CLI 首次运行需要在该真实 home 的 `profiles` 下创建 `headless`，但当前启动上下文对 `.dsh\profiles` 无写权限。非登录/网络/模型问题。
- **修复**：`DshCliTagWorker` 新增 `_effectiveDshHome = StoreRoot\ai-bridge\dsh-cli\home`；`EnsurePatchFileAsync` 每次运行创建该目录并把源 DSH home（设置/环境/默认 `%USERPROFILE%\.dsh`）的 `.credentials.yaml`（按大小/mtime 变化时）复制过去；`RunDshAsync` 的 `DSH_HOME` 改用该 app-local home。原 DSH home 只读凭据，不再写其 profiles/sessions/attachments；用户不需要手工建 headless profile 或改目录 ACL。
- **回归**：新增临时 WPF `DshFixQa`（14 行 PASS，见 `docs/dsh-fix-qa-results.txt`）：在同样无法写用户 `.dsh\profiles` 的受限进程里，以真实 `~/.dsh` 为源凭据，真实 DSH CLI 0.3.0-rc.4 打标成功 `已应用 1 · 失败 0`（内容=动画 AI、人物特写=无 AI）；app-local home 得到 `.credentials.yaml`、`profiles/headless/cordis.yml`，session 写入 `ai-bridge\dsh-cli\sessions`（`.jsonl.zstd`）；用户 `~/.dsh/profiles` 仍只 `desktop`。已有 failed 任务不自动重试，更新后重新右键提交即可。核心测试仍 12 组通过，重新打包保留 Data。

### 阶段 14：结构化标签库编辑器 + 标签过期机制（2026-12-19）

- **需求**：用户要求“标签库优化：1. 提供一个界面修改标签库 2. 提供过期机制。当标签库发生修改，图片标签下次重新更新时，去掉已经被删掉的标签（标签内容修改也视作删除）。”
- **结构化编辑器**：`TagLibrarySettingsWindow` 从单一 JSON 文本框改为可视化表单 + 新 `ViewModels/TagLibraryEditorViewModels.cs`（`TagLibraryEditorViewModel/TagTypeEditorViewModel/TagValueEditorViewModel`，INotifyPropertyChanged/ObservableCollection）。左侧类型列表、添加/删除/上移/下移；右侧编辑类型 key、显示名称、AI 判断说明，值列表逐行编辑 key/显示名称、RadioButton 设“无”、上移/下移/删除；“添加类型/添加值”自动生成合法且不重复的占位 key/name；删“无”值时自动在相邻剩余值中补选“无”。保留“导入 JSON…/导出 JSON…/填入内置默认/保存并应用”；保存前仍 Validate + Preview + 确认。新截图 `（截图未随仓库提供）`。
- **过期模型（schema v7）**：`TagLibraryRules.ComputeDefinitionHash(type,value)` 对 `type.Key/Name/Description/value.Key/Name/IsNone` 做 SHA-256（排除显示顺序/sibling values/id/颜色）；`image_tag_assignments.definition_hash TEXT NOT NULL DEFAULT ''`（schema v7，v6→v7 加列并 `BackfillAssignmentDefinitionHashes` 按当前库回填，保留全部人工/AI 分配）。`ImageTagAssignment.DefinitionHash` 随 Load/Save/Apply 读写；`TagLibraryRules.IsAssignmentExpired` 检测过期；`PreviewChange` 新增 `ExpiredAssignments/ExpiredManualAssignments` 并计入 `HasDestructiveChanges`。
- **语义**：只改显示顺序、给其他类型/值增删、增加新类型/值不使既有标签过期；修改类型显示名称/description、值显示名称或“无”标记（key/id 未变）→ 旧分配成为过期 tombstone，不立即删；修改 key 或删除类型/值仍立即级联删除。UI：`RefreshSelectedPhotoTags` 对过期行显示“过期 · 待更新”，有效选中值按该类型 `none`，IsManual/IsAi=false，tooltip 说明；`MatchesTagFilters` 对过期行按未标注/None；不匹配旧标签筛选。`TaggingJobCodec.CreateJob` 过滤过期 existingTags；`AiTagQueueService.EnqueueAsync` all-manual skip 忽略过期 manual。
- **下次更新清理**：`LibraryService.RemoveExpiredAssignmentsForImages` 在 `ApplyAiTagSuggestionsAsync` 和 `ApplyAiTagRunResultAsync` 解析新建议前调用 `SqliteCatalogStore.DeleteTagAssignments` 删除目标图片所有过期行（包括旧人工 Override），内存同步移除；`ResolveAiAssignments` 的有效 manual 集合只含未过期行；`SetImageTagAsync` 和 AI 新分配都写当前定义指纹。`DeleteTagAssignments` 与 SaveTagAssignments 一样备份 prev、单事务、revision++；`SetImageTagAsync` 的新人工选择覆盖过期的同 key 行并写入新指纹。真实 DSH 更新会先清过期再写入当前 AI 标签。
- **测试/验收**：Release 核心 12 组通过（第 12 组新增过期断言 + v6→v7 回填测试；其它 v6 断言改 v7）。WPF `TagExpiryQa`（45 行 PASS，见 `docs/tag-expiry-qa-results.txt`）：真实打开结构化窗口，点击 Add Type/Add Value 按钮生成“画质（高清/普通/无）”，把“照片”改名“实拍照片”；校验预览过期=1（人工=1）；应用后右侧显示“过期 · 待更新”、选中“无”、不记人工/AI、不匹配改名后的照片筛选、DB 中仍是 tombstone；再真实 DSH CLI 更新该图：`已应用 1 · 失败 0`，旧人工标签清掉，结果 `内容=动画（AI）/ 人物特写=无（AI）/ 画质=高清（AI）`，DB 无过期行且 3 条都有当前定义 hash；新截图 `09-tag-library-editor.png`。`CustomQa`（36 行）为旧 JSON 编辑窗口的历史记录。
- **文档/发布**：更新 README/architecture/tag-system/relocatable-cache/verification；schema v7 打包时保留 Data（用户现有旧任务和标签分配不动）；发布包自检确认 `user_version=7` 和内建库描述/指纹迁移。

### 阶段 15：标签英文 key + 双语显示名 + 界面中英文切换（2026-12-19）

- **需求**：用户提出“标签存储信息优化，key全部都用英文，配置上填写对应中文，UI面板上支持切换中英文显示。”
- **模型与存储**：`TagValueDefinition`/`TagTypeDefinition` 增加可选 `NameEn`（`NameEnOrKey` 空则回退英文 key）；`TagType`.NameEn / `TagValue`.NameEn；`BuiltInTagLibrary` 双语种子：Content/Close-up、Photo/Animation/Screenshot/None、No close-up/Foot/Hand/Chest；`TagLibraryCodec` 的 type/value JSON 增加 `nameEn`；`TaggingJobType/Value` 也带 `NameEn`；校验中文名必填、英文名≤80、同类英文名非空时唯一；key 规则仍只允许 ASCII 英文字母开头/字母数字下划线连字符（编辑器自动生成的占位 key 均是英文）。`ComputeDefinitionHash` 加入 `type.NameEn`、`value.NameEn`，修改英文显示名也会让旧标签过期。
- **schema v8 迁移**：`tag_types.name_en`、`tag_values.name_en`（`TEXT NOT NULL DEFAULT ''`）；v7→v8 `BackfillEnglishDisplayNames`：已有行先填英文 key，匹配内置中文名的内置项覆写为 Content/Photo/… 等英文显示名；随后清空并按含 `NameEn` 的新算法重算全部 `definition_hash`，确保旧标签不被误判过期。`SchemaVersion=8`；v1–v7 自动升级；新增 v7→v8 迁移测试。
- **结构化编辑器**：窗口加宽到 1160；类型编辑区增加“中文显示名（必填）”“English name（留空用 key）”；值行增加英文名输入列（key/中文名/英文名/无/排序删除）；左侧类型摘要显示 `中文 / English`；`AddType/AddValue` 默认生成英文 key 及英文占位名；BuildTypes 带 NameEn。
- **UI 标签语言切换**：`AppSettings.TagDisplayLanguage`（默认 zh-CN；英文 en-US，settings.json 持久化）。主窗口顶栏右侧“标签显示 中文 / EN”`SegmentedRadioStyle` RadioButton 绑定 `IsChineseTagDisplay`/`IsEnglishTagDisplay`。`AppViewModel` 新增 `TypeDisplayName/ValueDisplayName`，`RebuildTagFilters` 与 `RefreshSelectedPhotoTags` 使用本地化名称；Title/badge：Tag filters/Tag filters Clear/All、Tags/Manual choice=Override、AI tagging…、Expired · Pending update/Expired tooltip、Unlabeled、Manual · Override 等英文版；中文默认保持原样。切换仅影响标签显示相关 UI（左标签筛选、右标签面板、顶部开关/标题与来源徽标/tooltip），不改存储 key/ID/选择/筛选状态，其它应用 chrome 仍中文；偏好保存到 settings。
- **验收**：核心 12 组通过（新增 NameEn JSON 往返、英文显示名重复拒绝、v7→v8 迁移/重算指纹后旧人工标签不过期；现有 schema 版本断言升到 8）。`BilingualQa` 45 行 PASS（见 `docs/bilingual-qa-results.txt`）：真实结构化窗口加载 内容/Content、照片/Photo，点击 Add Type/Add Value 编辑 `quality/Quality`、`hd/高清/HD`、`normal/普通/Normal`，改 photo 中文“实拍照片”+英文“Real Photo”→过期；中文界面显示 内容/实拍照片/过期，切 EN 后右栏 Content + Real Photo/Animation/Screenshot/None + Expired · Pending update，左栏 Tag filters/Content/Close-up/Quality/All/HD/Normal，持久化 en-US；切回中文 zh-CN；再切 EN 并真实 DSH 更新：`Content=Animation (AI)`、`Close-up=None (AI)`、`Quality=HD (AI)`，无过期行/hashes 非空/all keys ASCII/all name_en nonempty。新截图 `09-tag-library-editor.png`（1160×880 双语列）+ `10-tag-display-english.png`（1540×960 English 标签显示）。
- **文档/发布**：更新 README/architecture/tag-system/verification/relocatable-cache；打包保留用户 Data（schema 自动 v8），发布包自检 `user_version=8`。

### 阶段 15 后续修复：v6 旧库升级误报索引损坏（2026-12-19）

- **现象**：用户实际 schema v6 的图库（585 张图，14/16 条标签分配）在启动新版本时显示“图库索引无法读取”；`Data` 下每次尝试留下 `library.sqlite.corrupt-<时间>`，恢复后用备份（rev18）再试仍失败。实际 SQLite `PRAGMA integrity_check` 全部为 `ok`，不是数据库物理损坏。
- **复现/根因**：在真实旧库副本上调用 `SqliteCatalogStore.OpenExistingStore()` 得到 `StoreCorruptedException` 内层：`no such column: name_en`，栈在 `BackfillAssignmentDefinitionHashes` ← `UpgradeSchema(userVersion=6)`。阶段 15 把 `NameEn` 加入 `ComputeDefinitionHash` 并让该 backfill 查询 `tag_types.name_en`，但 v6→v7 分支在 v8 添加 `name_en` 列之前就调用了它；v6 只有 `description`，没有 `definition_hash/name_en`。异常被包装成 StoreCorruptedException，触发 `TryRestorePreviousAsync`；备份同为 schema v6，同样失败，于是良性数据被反复当作损坏复制备份。测试旧库是用当前 schema 建好后再 DROP 个别列，仍留着 `name_en`，因此没有暴露顺序问题。
- **修复**：`UpgradeSchema` 的 `<7` 分支只给 `image_tag_assignments` 加 `definition_hash` 列，不再调用 backfill；唯一 backfill 延迟到 `<8` 分支：添加 `tag_types.name_en`/`tag_values.name_en` → `BackfillEnglishDisplayNames` → 清空并按包含 `name_en` 的算法重算所有 `definition_hash`。所有旧版本（v1–v7）都会经过 `<8` 分支，所以哈希仍会被填好。
- **回归测试**：`SQLite Catalog` 测试的模拟 v5/v6 旧库现在真实 DROP `name_en`（v5 还 DROP description；两者也 DROP definition_hash），确保升级先加全列再回填；Release 12 组全过。用真实用户 `library.sqlite` / 最新 rev19 `corrupt-20261219-174345` 的副本跑 current Core：`OPEN OK`、`user_version=8`、`integrity_check=ok`、revision/分配保留（14/16 条）、`definition_hash` 无空值、双语名 Content/Photo/Close-up 等回填成功。
- **数据恢复**：原 `library.sqlite`/backup 是 rev18 schema6；首次升级前的最新副本 `library.sqlite.corrupt-20261219-174345` 是 rev19 schema6（16 条分配，比 rev18 多 2 条）。打包后可将这个最新完整快照放回 `library.sqlite` 再启动修复版；原所有 `corrupt-*` 与 `library.prev.sqlite` 保留。已修复版不再需要手工改库。

### 阶段 16：基于 585 张图库样本的 builtin-v2 标签库（2026-12-19）

- **用户审核结果**：`rating` 改成“全年龄 / 色图 / 黄图”（英文由实现权衡→ `general / suggestive / explicit`，加必需 `none` 无法判断）；不要人数、性别、发色、发型、瞳色、表情；第二批全部不做；扩展人物特写；升级现有 content；多标签种类先放，下一步支持多标签类型功能。
- **种子/版本**：`BuiltInTagLibrary.Version = "builtin-v2"`，`Definitions`：content（photo/illustration/anime_frame/game_cg/comic/sketch/render_3d/ui_screenshot/meme/text/none）、closeup（旧5值+legs/thighs/hips/armpits/navel→10值）、rating（general/suggestive/explicit/none）；全部中英文名、description 齐备（rating 描述三档规则，不推断角色年龄；suggestive 为色图/擦边，explicit 为黄图/R-18）。`LegacyV1Definitions`/`CreateLegacyV1Library`/`IsPristineLegacyV1` 保存旧 v1 种子用于识别。
- **自动迁移**：`LibraryService.InitializeAsync` 在加载标签库后检测 pristine builtin-v1，自动 `ApplyTagLibraryAsync(CreateLibrary v2, "builtin-v2")`；自定义库不动。`SqliteCatalogStore` 的旧描述/英文名回填兼容 Legacy v1 种子（`LegacyV1Definitions.Concat(Definitions)`），否则旧 animation/screenshot 的 name_en 回填不全会导致识别失败。旧 content 值 animation/screenshot 移除（相关分配级联），剩余旧分配因描述/名称变化而过期；旧 closeup 分配因描述扩写而过期，expect next AI update re-label。此改动不增 schema 版本（仍 v8）。
- **测试/QA**：核心 12 组全过（新增 builtin-v2 默认 3 类型/新值检查、旧 builtin-v1→v2 自动升级断言、rating 全人工跳过调整、旧测试值映射 illustration/ui_screenshot）。`TaxonomyQa` 40 行 PASS：真实 585 张 rev23 v1 快照 → Initialize 自动升 v2、revision24、3 类型、删 animation 后剩 14 条分配全部过期；`illustration/legs/suggestive` 新建议可使真实图 3 条 active；全新 WPF+真实 DSH 样例得 `内容=插画(AI) / 人物特写=无(AI) / 内容分级=全年龄(AI)`，右侧/筛选都显示新类型与新值。log 位于 `docs/taxonomy-qa-results.txt`。
- **文档/发布**：README/tag-system/architecture/verification 更新 builtin-v2 表与迁移说明；更新测试结果。旧 screenshots 的 `builtin-v1` 字样为阶段15历史截图（未重拍），行为以代码/QA 为准；下一步支持多标签类型/服装配饰等。

### 阶段 17：多选标签类型（schema v9，2026-12-19）

- **需求**：用户要求“现在开始实现多标签的功能，基本功能和种类标签类似。功能上支持多选”。在既有类型化标签（单选）基础上增加类型级的 `MultiSelect` 能力；保留单类型“无”属性（多选中与正选互斥）；未擅自新增内置服装/配饰类型（内置 content/closeup/rating 仍单选，可在编辑器勾选/新建任意多选类型）。
- **模型/编辑器/API**：`TagTypeDefinition.MultiSelect`（默认 false，JSON `multiSelect`）；编辑器类型详情新增“允许多选”复选框，`TagLibraryEditorViewModel.MultiSelect`→`BuildTypes`→codec/校验/`ApplyTagLibrary`→`LoadTagLibrary`。`TaggingJobType.MultiSelect`、`TaggingJobDocument.Instructions`、`DshCliTagWorker.BuildPrompt` 改为分单选/多选规则（single 恰好一条；multi 所有适用值，同为 type 多条 tags；没有才只返回 isNone；不混用）。`ToSuggestions` 校验重复值、单选多值、多选 none+正选；`ResolveAiAssignments` 多选去重后保留所有正选值（有 none 优先 none），单选仍最后有效值；任一有效 manual 行冻结整个多选类型。`ApplyAiTagSuggestionsAsync`/`ApplyAiTagRunResult` 按类型整组替换多行 AI，`SaveTagAssignments` 按(image,type)先删后插整组，`ReplaceMemoryAssignments`。新增 `SetImageTypeTagsAsync`/`ToggleImageTagAsync`，`SetImageTagAsync` 保持单选/单值替换兼容。定义哈希只对 multi 追加标记，旧单选哈希不变，单选↔多选过期旧分配。
- **schema v9**：`SchemaVersion=9`；`tag_types.multi_select INTEGER NOT NULL DEFAULT 0`；`image_tag_assignments` 主键重建为 `(image_id,type_id,value_id)` 以允许每图每类型多行；迁移建新表复制/改名/重建索引，保留旧列/外键/分配；`<8` 在 hash 回填前先加 `multi_select`（修了 v7 等旧库先走 `<8` 时 Backfill 读不到 multi_select 的报错）；旧单选哈希仍有效。测试模拟 v7 旧单主键重建并验证 user_version=9、列存在、主键三列、旧标签未过期。
- **UI**：右侧多选类型用 Checkbox 风格（新增 `SegmentedCheckStyle`），显示多选高亮；点击追加/移除、移除最后正选回落无、点击无清正选、无+正选互斥；人工多选后整个类型 Override。左侧筛选多选类型同样 Checkbox，同类型 OR、跨类型 AND、全部/清除正常；`_tagFilters` 改 `Dictionary<int,HashSet<int>>`；`TagFilterTypeViewModel`/`TagOptionViewModel.IsMultiSelect` 与 `TagTypeViewModel.IsMultiSelect` 控制模板。未标注/过期徽标等沿用既有逻辑（按有效行集合）。
- **测试**：核心 Release **13 组**全过，新增第 13 组 `TestMultiSelectTags`（多选类型/JSON/job 标记/手工集合写改/Toggle/无互斥/AI 多值写入与 none 替换/人工冻结类型/existingTags 两行 manual/ToSuggestions 校验/真实队列轮询多选写入并二次替换/只过期改名单值/下次更新重写）。`MultiTagQa` **80 行 PASS**（`docs/multitag-qa-results.txt`）：真实 585 图 v8 rev24 builtin-v2 快照升 v9 保留 585/24/3 类型/14 过期；全新 WPF + 自定义 `scene_elements` 多选类型（sky/building/night/water/none）验证右侧 checkbox、manual 切换、b 单值、筛选 OR/AND/Clear、编辑器真实窗口复选框 checked；真实 DSH CLI 返回 `天空 / 建筑 / 夜色 / 水面` 四个 AI 多选并存储 4 行。新截图 `（截图未随仓库提供）`。
- **未做/界限**：本次是通用多选能力；没有新增内置服装/配饰类型，也没有改变旧 builtin-v2 的类型。下一步可基于此添加具体多选种类与词表；多选人工 Override 设计为**整类型冻结**（而非单值冻结）；如需要单值级混合可另议。

### 阶段 18：builtin-v3 内置 P0+P1 多选词表（2026-12-19）

- **审核**：用户对“多选标签库内容”提案回复“P0 和 P1 都加一下”。全部 8 类采用 multiselect 内置，不删减：P0 `outfit` / `accessories` / `character_features` / `pose_action` / `props` / `scene`；P1 `theme` / `adult_elements`。原 `content/closeup/rating` 仍单选；仍不加人数、性别、发色/发型/瞳色/表情/画风/氛围/文字语言/角色作品作者等。
- **种子**：`BuiltInTagLibrary.Version="builtin-v3"`、`LegacyV2Version="builtin-v2"`；`SeedType` 加 `bool MultiSelect=false`；原 builtin-v2 三种子保留为 `LegacyV2Definitions`；新增 `MultiSelectDefinitions` 8 类（全部 `MultiSelect=true`，中英文名与 description 逐 key 解释，各带唯一 `none` 无）；`Definitions=LegacyV2Definitions.Concat(MultiSelectDefinitions)` 共 11 类型。值数：outfit 29(28+none)、accessories 24(23+none)、character_features 10(9+none)、pose_action 24(23+none)、props 15(14+none)、scene 22(21+none)、theme 18(17+none)、adult_elements 23(22+none)；新 165 值（157 positive+8 none），全库 190 值。`SeedTagLibraryIfEmpty` 改为绑定 `multi_select`（不再硬编码0）；`CreateLibrary` 传 `seed.MultiSelect`；新增 `CreateLegacyV2Library`/`IsPristineLegacyV2`；`LibraryService.InitializeAsync` 对 pristine v1 或 v2 自动升 v3（自定义不动）。schema 仍 v9（无需新列）：原三类型定义/hash 未变，已有标签保持原有效/过期状态。
- **测试**：Release **13 组**全过。默认/迁移计数 3→11；断言 8 多选类型 MultiSelect true、positive+none 值数与双名/description；新增 v1→v3、v2→v3 自动升级（原 v2 定义检测、保留手工 photo 有效、新增 outfit AI 双值）；旧测试自定义 key `outfit`/`scene` 改名 `outfit_test`/`scene_test`；全人工跳过 b 对全部 11 类写 manual。`BuiltinV3Qa` **72 行 PASS**（`docs/builtinv3-qa-results.txt`）：真实 585 图 schema9 builtin-v2 rev24 快照初始化自动升 v3、rev25、11 类型、14 旧过期保留；全新 WPF+builtin-v3 右侧 11 行（8 多选 Checkbox+3 单选）、sidebar 11 组、内置 outfit 人工选水手服+女仆装写两行 SQLite/切换/筛选 OR/Clear、编辑器加载与 BuildTypes；真实 DSH 处理 b.jpg 返回 `内容=插画 / 人物特写=无 / 内容分级=全年龄 / 服装=无 / 配饰=无 / 角色特征=无 / 姿势与动作=无 / 道具=车辆/交通工具 / 场景元素=户外·天空·日落/黄昏·水面/海·城市/街景 / 主题与世界观=现代 / 成人元素=无`（全部 AI，各多选行数=选中数），a 的手工 outfit 双选保持；新截图 `（截图未随仓库提供）`。
- **文档/发布**：README、tag-system §2.5、architecture、verification 更新；打包后对实际 585 图 Data 运行新 exe 自动升 builtin-v3（详见 verification 的阶段18交付/最终 zip 段）。多选内置词表按审核逐字采用提案中的 key/中英文名；含 `adult_elements`（P1）可用时可整类删除/改 description。

### 阶段 19：builtin-v4 closeup 多选 + 足部装饰 foot_decor（2026-12-20）

- **用户改动**：“1. 身体特写部分改成多选；2. 添加单独的足部装饰分类，分棉袜、黑丝、白丝、其他颜色丝袜、裸足、各类鞋等，详细信息你来填。”
- **种子/版本**：`BuiltInTagLibrary.Version="builtin-v4"`、`LegacyV3Version="builtin-v3"`、`LegacyV3Definitions=LegacyV2Definitions.Concat(MultiSelectDefinitions)`（保留原 v3 11 类型完整种子）、`CreateLegacyV3Library`/`IsPristineLegacyV3`；`InitializeAsync` 对 pristine v1/v2/v3 自动升 v4，自定义库不动。`Definitions` 12 类型 202 值：`content` 11 / `rating` 4 单选（15 值）；`closeup` 改 `MultiSelect=true`，保留 9 正选+none，description 改为多选可叠身体部位（foot/hand/chest/legs/thighs/hips/armpits/navel，例 foot+legs；no_closeup 与身体部位互斥提示；none 系统无值）；新增 `foot_decor` 足部装饰 / Footwear & hosiery（17+none=18）：cotton_socks 棉袜、black_stockings 黑丝、white_stockings 白丝、other_color_stockings 其他颜色丝袜、thighhighs 过膝袜、garter_belt 吊袜带、tabi_socks 足袋、barefoot 裸足、high_heels 高跟鞋、mary_janes 玛丽珍鞋、loafers 乐福鞋、sneakers 运动鞋、boots 靴子、sandals 凉鞋、slippers 拖鞋、japanese_sandals 木屐/草履、other_shoes 其他鞋、none 无；description 逐项界定棉袜/丝袜颜色/材质/鞋类累加、裸足互斥、无脚选 none。`accessories` 移出 stockings/thighhighs/pantyhose/garter_belt/boots/high_heels 六值（统一由 foot_decor 表达），剩 17+none=18 并更新 description 指向 foot_decor。其他 7 个多选类型不变。
- **升级影响**：schema 仍 v9，不新增列；v1/v2/v3 自动升 v4。`closeup` 多选标记+description 变化使旧 closeup 分配过期；`accessories` 移除值 cascade、余行因说明变化过期；其他未改类型 hash 不变、已有有效标签保留；新 foot_decor 初始无分配。真实 builtin-v3 populated 快照 rev30：75 分配（62 active/13 expired）→ rev31，未受影响 active 50 保留，旧 closeup/accessories active 过期，旧 thighhighs 2 行删除，剩 73 行（50 active/23 expired）；旧行待各图下次 AI 更新或人工重标。
- **测试**：核心 Release 13 组全过（计数 12；multiExpect 包含 closeup 9、foot_decor 17、accessories 17；foot_decor 17 键与用户指定中文名，accessories 无旧6键；v1/v2→v4、pristine v3→v4 自动升级与旧标签状态/多选写入断言；旧自定义 key outfit_test/scene_test 仍避免冲突）。`BuiltinV4Qa` **90 行 PASS**（`docs/builtinv4-qa-results.txt`）：真实快照 v3→v4/rev31/12类型/值数/旧 active50 保留/旧 closeup+accessories 过期/2条 thighhighs 级联/73行；真实副本 closeup 手工 foot+chest 两行、foot_decor 手工黑丝+高跟鞋两行并入库；全新 WPF builtin-v4 12 行(10多选+2单选)/12筛选组、closeup 人工足部+胸部与 foot_decor 人工黑丝+高跟鞋、切换/筛选/Clear、编辑器 12 类/BuildTypes；真实 DSH 处理 b.jpg 12 类全 AI，closeup=无、foot_decor=无，场景元素 5 值、道具车辆等；`已应用1失败0`，DB 行数=UI选中数，a 手工作品保持；新截图 `（截图未随仓库提供）`。
- **文档/发布**：README、tag-system §2.6、architecture、verification 更新；打包后对实际 585 图 Data（rev30 builtin-v3）运行新 exe 自动升 builtin-v4，详见 verification 阶段19交付/最终 zip 段。

## 3. 第一版主要功能清单

| 模块 | 已实现能力 | 状态 |
|---|---|---|
| 来源管理 | 添加多个文件夹或单张图片文件（单文件来源）、拖入文件夹/图片、移除来源（不删原图）、按来源筛选、离线标记/重定位、网格/列表右键从图库删除单张图片 | 已发布（单文件导入为阶段 8、右键删除为阶段 9 增补） |
| 标签系统 | 内置类型化标签库/每类无属性；右侧显示与人工选择（Override 徽标）；侧栏标签筛选/组合/清除；AI JSON 导出/回写接口；**自定义标签库结构化编辑窗口（英文 key、中文/English 显示名、description、无单选、增删排序；JSON 导入导出/恢复内置）**；**标签过期机制（修改 type/value 名称/英文名/说明/“无”标记使旧分配过期；下次 AI 更新清除并重标）**；**标签面板中文 / English 切换（持久化偏好）**；schema v8 | 已实现（阶段 10 增补，阶段 13 自定义库，阶段 14 过期与结构化界面，阶段 15 双语显示；视觉模型仍由 DSH CLI 提供） |
| AI 自动标签与通用批量 | 导入新图片时自动 AI 标签偏好（默认关）；StoreRoot `ai-bridge` outbox/inbox + SQLite run 台账；**内置 DSH CLI headless worker 自动消费并写回（复用当前 DSH `deepseek-account/deepseek-flash` 登录，每 run ≤4 图，read-only）**；右键单张“更新 AI 标签…”；通用批量选择模式/动作条（批量 AI 标签、批量从图库删除，单事务）；schema v5 | 已实现（阶段 11 增补、阶段 12 内置 DSH CLI；其他 API Key provider/HTTP provider 尚未实现） |
| 索引与持久化 | 版本化二进制索引；启动先载入缓存；增量重扫仅重读变化文件；离线保留记录 | 已发布 |
| 浏览视图 | 自适应网格缩略图；详细列表；切换时保持选中与预览同步 | 已发布 |
| 排序 | 名称自然排序、修改日期排序，均支持升降序；排序设置持久化 | 已发布 |
| 预览 | 右侧高清预览；全窗口灯箱；上一张/下一张循环；Esc 关闭 | 已发布 |
| 元数据 | 拍摄时间、GPS/海拔、相机/型号/镜头/ISO、来源相册、目录、修改时间；无则“未记录” | 已发布 |
| 缓存 | 缩略图磁盘缓存 + 内存 LRU + 并发合并；预览内存 LRU + 取消；清理缩略图缓存 | 已发布 |
| 原图保护 | 只读访问原图；不复制/不写入；读取/解码前后哈希与时戳校验 | 已发布 |
| 交互 | 键盘方向键/Home/End/Enter、Ctrl+O、F5、Ctrl+1/2、灯箱左右键；拖放添加；Toast 提示 | 已发布 |
| 交付 | 便携 zip、Release 应用、演示图库、自动化测试、性能报告、验收截图、README/架构文档 | 已发布 |
| 可迁移缓存和稳定原图关联 | ConfigRoot/StoreRoot 分离；bootstrap 与 StoreLock；SQLite 索引/备份恢复；复制迁移/切换现有/回滚；稳定身份与重定位；启动先显示后校对；恢复界面 | **已实现（2026-12-18）** |

## 4. 技术框架总览

```text
┌───────────────────────────── WPF 界面层 ─────────────────────────────┐
│ App.xaml / MainWindow.xaml       三栏布局、主题、灯箱、输入、窗口状态       │
│ AppViewModel                     来源筛选→排序→行分块；扫描/预览/选中状态    │
│ PhotoItemViewModel / SourceFilter…  显示格式化、弱引用缩略图、选中状态       │
│ Controls/RoundedImage + Themes  自绘圆角图片、统一样式资源                 │
└───────────────────────────────┬──────────────────────────────────────┘
                                │ 仅 UI 线程触碰绑定/集合/窗口
┌───────────────────────────── 核心层 PicViewer.Core ───────────────────┐
│ LibraryService    来源管理、增量复用、离线保留、重定位、v1 迁移、备份恢复    │
│ Sqlite/SqliteNative + SqliteCatalogStore  内置 winsqlite3、WAL、delta、备份 │
│ Storage/Bootstrap/Descriptor/Lock/Relocation  指针、校验、互斥、暂存复制     │
│ WindowsPropertyMetadataReader  COM 属性存储只读读取                       │
│ PhotoComparer     StrCmpLogicalW 自然排序 + 日期排序                       │
│ ThumbnailService(v4) / PreviewService / LruCache  缓存、解码、并发、取消    │
│ AppPaths / SettingsStore / AppSettings  ConfigRoot/StoreRoot、StartupCheckMode │
└───────────────┬───────────────────────────────┬────────────────────────┘
                │                               │
      Windows Property System              Windows Imaging Component (WIC)
                │                               │
             原始图片（FileAccess.Read，永不写入）
```

### 关键技术点索引

| 主题 | 代码位置 | 要点 |
|---|---|---|
| SQLite 索引 | `src/PicViewer.Core/Sqlite/SqliteNative.cs`、`Storage/SqliteCatalogStore.cs` | Windows 自带 winsqlite3 P/Invoke；WAL、外键、delta 事务、在线备份、StoreId/quick_check；`tags/image_tags` 与 FTS5 能力预留 |
| 增量扫描/稳定身份 | `src/PicViewer.Core/LibraryService.cs` | `(SourceId, RelativePath)+FileStamp`；ImageId 稳定；re-home；离线保留；RelinkSourceAsync；v1 迁移/备份恢复 |
| 可迁移存储 | `Storage/BootstrapStore.cs`、`StoreDescriptor.cs`、`StoreLock.cs`、`StoreRelocationService.cs`、`AppPaths.cs` | ConfigRoot/StoreRoot；bootstrap active/previous 原子切换；StoreId 互校；store.lock；暂存复制+校验+发布；旧缓存保留 |
| 只读元数据 | `src/PicViewer.Core/Metadata/ImageMetadataReader.cs` | `SHGetPropertyStoreFromParsingName` 只读；`PROPVARIANT` 解析与释放 |
| 方向校正 | `src/PicViewer.Core/Imaging/ImageDecodeHelper.cs` | 显示尺寸与存储尺寸分离；`TransformedBitmap` + 冻结 |
| 缩略图缓存 | `src/PicViewer.Core/Imaging/ThumbnailService.cs` | v4 键 `ImageId+FileStamp+方向/尺寸`（不依赖绝对路径）；旧 v3 仅迁移；SetCacheDirectory；内存 LRU 256；并发合并；防旧任务写回 |
| 虚拟化界面 | `src/PicViewer/MainWindow.xaml(.cs)`、`AppViewModel.cs` | 行分块 + 回收虚拟化；弱引用位图；滚动居中；列表/网格/灯箱同步 |
| 应用数据 | `src/PicViewer.Core/AppPaths.cs` | ConfigRoot（bootstrap/settings/logs）与 StoreRoot（library.sqlite/prev/thumbnails/store.json/store.lock）分离；隔离 --data-dir 同目录 |
| 设置/恢复 UI | `StorageSettingsWindow.xaml(.cs)`、`MainWindow.xaml(.cs)`、`ViewModels/AppViewModel.cs` | 存储与启动设置、迁移遮罩、恢复遮罩（重试/选择其他位置/默认位置新建）、三种启动模式、离线来源“定位” |
| 质量体系 | `tests/PicViewer.Core.Tests/`、`tests/fixtures/` | 自建断言框架；确定性夹具；SHA-256/时间不变断言；内置基准 |
| 发布 | `scripts/build-release.ps1` | 发布、清理演示状态、带 SampleGallery/docs/README、生成 zip |

## 5. 关键设计取舍与经验

1. **不把原图拷入缓存**：缓存只保存元数据与派生缩略图，原始文件留在手机/相册来源位置。这样天然保留全部 EXIF/XMP/私有元数据，也使图库数据体积小。
2. **从二进制快照到 SQLite 的取舍**：第一版 UI 需要全部记录做排序投影，`catalog.bin` 顺序读 100,000 条约 67 ms、写约 43 ms，所以 v1 当时未上数据库。迭代中用户明确要求“必须使用 SQLite”为后续标签与搜索做准备；实现选择 Windows 内置 SQLite + P/Invoke（排除 NuGet 依赖），接受 100k 首次写入约 2.5 s、载入约 260 ms、索引 33.74 MB 的成本，用增量事务/心跳/在线备份/后台校对把日常体验保住。事实说明：SQLite 的查询/事务/外键/在线备份与 schema 演进比继续堆自定义二进制更适合下一阶段。
3. **缓存分层，磁盘只存缩略图**：原图解码按显示尺寸限制；视图模型只弱引用缩略图，强引用由固定容量 LRU 持有，避免滚动遍历后内存随图库增长。
4. **元数据的“系统边界”**：通过 Windows Property System 取常用字段，方向/尺寸以系统归一化结果为准并在真实夹具上验证；不对缺失字段做猜测（例如截图的拍摄时间显示“未记录”）。
5. **用户体验与无障碍同样是功能**：修复过空详情底层透出、排序后顶部半截行、预览入口只能用鼠标而 UIA 不能触发、主题画刷笔误、ProgressBar 只读属性错误绑定等问题；最终交付前以真实可视树渲染截图复核。
6. **离线构建保障**：项目不引入第三方 NuGet 包；在 NuGet 不可达的本机环境也能从 .NET 目标包离线还原和构建。
7. **发布构建必须实际解压验证**：不仅编译通过，还把 zip 解压到空临时目录运行 `--add-folder SampleGallery --self-test`；检查新品牌窗口标题、30 张加载、预览成功、便携数据目录创建和未发生扫描异常。

## 6. 当前质量基线

| 验证 | 结果 |
|---|---|
| 核心自动化测试（Release） | 12 组全部通过（排序、SQLite Catalog 含 v1–v7→v8 升级（含 name_en 回填/定义指纹重算）、Config/Store/bootstrap、元数据、缩略图/预览 v4、图库生命周期、v1 迁移与复制/重定位、单文件来源、图库删除/排除持久化、标签系统、AI 队列/文件桥与批量删除、自定义标签库/过期/双语）；另 WPF `AiQa` 48 行、真实 DSH CLI `DshQa` 19 行、`DshFixQa` 14 行、`CustomQa` 36 行（旧 JSON 编辑器）、`TagExpiryQa` 45 行、`BilingualQa` 45 行 PASS（`docs/*-qa-results.txt`） |
| AppViewModel 存储流程 QA（临时 WPF STA 验证程序） | 复制迁移/恢复上一位置/切换现有/新建空库/缺失数据盘恢复/损坏默认库恢复全部通过 |
| 100,000 条修改日期排序 | 新→旧约 18.5 ms；旧→新约 16.9 ms |
| 100,000 条名称自然排序 | 约 0.32 s |
| 100,000 条 SQLite：大小 / 首次写入 / 载入 | 33.74 MB / 2519 ms / 260.3 ms |
| 100,000 条增量保存（含事务与上一版在线备份）/ 心跳 | 120 ms / 2.62 ms 每次 |
| 100,000 条在线备份 | 106 ms · 33.74 MB |
| 30 张示例图：首次扫描 / SQLite 重载 / 未变化增量扫描 | 76 ms / 2.1 ms / 4 ms |
| 30 张缩略图：首次生成 / 新实例 v4 磁盘命中 | 164 ms / 4 ms（生成 0 张） |
| Release 自检/截图 | 主窗口照片 30、后台校对完成、预览已加载、storageReady=true；7 张真实可视树截图（含新存储与启动设置窗口、单文件来源）；单文件 `--add-file` 仅入 1 张且重启仍 1 张 |

完整断言与验收记录见 [verification.md](verification.md)，性能方法见 [benchmark-results.md](benchmark-results.md)。

## 7. 当前已知限制与技术债

- 标签/评分与全文搜索的界面尚未接线；`tags`/`image_tags` 表和 FTS5 能力已就绪，缺 schema 升级/FTS 触发器/查询 UI。
- 严格内容哈希、`FileKey` 同卷改名匹配、孤立缩略图自动 GC、界面内取消迁移尚未实现；旧缓存/旧数据位置不自动清理。
- 同一 StoreRoot 同时只允许一个实例，未提供只读并行模式；复制迁移失败可回滚指针，但极端磁盘满/掉盘仅按异常回滚路径处理，未做断电注入矩阵。
- 来源筛选选中项仍以路径字符串保存（重定位时已同步更新），未改 SourceId 持久化；UI 未加入存储占用空间预检/进度百分比的精细估算。
- SQLite 100k 载入 260 ms 高于 v1 的 67 ms，是有意的引擎取舍；详见性能报告。
- 预览只有适应窗口，没有缩放/平移；未在真实 iPhone/Android 数万张混合格式图库上做完整压力测试；HEIC/AVIF 依赖系统 WIC 扩展。
- 源码项目/命名空间仍为 `PicViewer` 技术代号，与产品名不同；这是有意的稳定边界。

## 8. 交付物与复现入口

| 交付物 | 位置 |
|---|---|
| 可运行产品 | `src/PicViewer/` · `MeowGallery.exe`（发布目录 `dist/MeowGallery/`） |
| 核心库 | `src/PicViewer.Core/` |
| 自动化测试/基准 | `tests/PicViewer.Core.Tests/`、`tests/fixtures/` |
| 演示图库生成 | `scripts/generate_demo_gallery.py` → `samples/demo-gallery/` |
| 发布打包 | `scripts/build-release.ps1` → `dist/MeowGallery-1.0.0-win-x64.zip` |
| 产品说明 | [README.md](../README.md) |
| 架构与验收 | [architecture.md](architecture.md)、[verification.md](verification.md) |
| 迭代设计/实现记录 | [design/relocatable-cache.md](design/relocatable-cache.md)（已定稿/已实现） |

**本轮结果一句话**：缓存成为可整体搬家的 SQLite 派生数据仓库，原图凭稳定身份与文件签名被重新找到，启动先信任已验证的缓存、把核对放到首屏后后台；复制切换与回滚旧位置都保留，不碰原图。

## 9. 阶段 20：开放式研究标签（2026-12-21）

- **需求**：标签库支持开放式标签，值不再来自固定词表，而由大模型按图片内容研究生成（必要时只读联网）；新增作品 IP（官方名/常用简称）、角色、Coser、来源平台、原帖链接。
- **规范**：先写 OpenSpec change `add-open-research-tags`（proposal/design/tasks + 4 个 capability deltas），实现后归档并更新当前 specs；README 仅保留功能摘要，迭代名称只记在 `docs/development.md`。
- **模型/存储**：`tag_types.is_open`、`image_open_tags`（schema v10）；`ImageOpenTagAssignment`、开放式类型唯一 none sentinel、自由文本/URL 校验与类型级定义哈希；手工添加/切换/none、Override 冻结、动态筛选、可点击 http(s) 链接。
- **内置库**：`builtin-v5` = v4 的 12 个封闭类型/202 值 + 5 个开放多选类型（ip / character / coser / source_platform / source_url，各只有 none），共 17 类型/207 值；pristine v1–v4 自动升级 v5，原封闭定义哈希保持不变。`tag-library/builtin-v5.json` 为纯定义快照。
- **AI**：job 类型新增 `openEnded`；开放结果按自由文本/URL/multi 规则校验，事务回写；DSH prompt 要求先 read_image，开放研究主动调用只读 web_search/web_fetch，以可见证据为准，不确定返回 none，不编造链接。
- **验证**：核心 Release 15 组全过（新增开放标签与迁移两组）；隔离真实图库副本 schema9→10/v4→v5 后 585 图与 9480 封闭有效分配保留；真实 DSH 单图研究中会话显示 read_image + 3 次 web_search，coser 正值成功应用，证据不足的 URL/平台保持 none；真实 WPF capture 渲染开放 chips/徽标/输入框/动态筛选。详见 [open-tags-qa-results.txt](open-tags-qa-results.txt)。
- **尚未做的事**：实际 585 图库仅完成 schema/builtin 自动迁移，**未批量发起开放研究**；已有个别图片仅在隔离副本做过真实 DSH 试跑。研究准确率、原帖链接命中率与较慢的联网耗时需要后续批量实测。

## 10. 阶段 21：DeepSeek API 直接研究 worker（2026-12-21）

- **起因**：DSH `web_search` 实际走旧式 Messages 文本搜索（仅文字、thinking disabled、web_search_20250305）；没有图片输入/图片搜索，导致机甲图 IP/角色全部保守返回 none。DeepSeek 官方服务端工具 `deepseek_web_search` + thinking 支持 image search / deep search / open_page / find_in_page，另可用 `deepseek_read_url` 读链接。
- **实现**：新增 `DeepSeekApiTagWorker`（IAiTaggingWorker），直接 POST `{baseUrl}/chat/completions`：实际 JPEG data URL（本地 WIC 解码、方向校正、最长边≤1600）、`deepseek-flash`、`thinking.enabled`、`reasoning_effort=high`、`deepseek_web_search` + `deepseek_read_url`、stream=false。最终 JSON 继续走现有 inbox→PollAndApply→ToSuggestions→manual Override/ledger 事务路径。
- **设置**：`AppSettings.AiDeepSeekApiKey/BaseUrl/Model/ReasoningEffort/TimeoutSeconds`，`AiTaggingEngine=deepseek-api` 选择新 worker（缺省/未知回退 dsh-cli）；可读 `DEEPSEEK_API_KEY` env。StorageSettingsWindow 增加 worker 复选框、PasswordBox、保存并重启 worker 按钮与状态；deepseek-api 时 UI 按 1 图/run 入队（每条有完整深度搜索预算），DSH 仍为 4 图/run。
- **失败处理**：无 key 不发请求并标 failed；HTTP 错误显示状态码/可读 message（不泄露 key）；finish_reason 非 stop、缺 choices/content、无效 JSON、imageId/libraryVersion 不匹配均标 failed 且不写半份结果；异常消息包含内层原因（不再只有笼统 SSL 文案）。
- **真实 API 验证**：用户提供有效 key 后，对之前全 none 的机甲图复测：DeepSeek 报告 `tool_image_search=5, tool_search=28, tool_fetch=1`，返回 ip DARLING in the FRANXX / DITF / ダリフラ / 国家队、character 鹤望兰号 / Strelizia；实际库重打标 run `b129e93c…` applied，rev200，旧 none 被原子替换，source_platform=Pixiv 低置信候选，来源链接仍保守 none。详见 [deepseek-research-worker-qa-results.txt](deepseek-research-worker-qa-results.txt)。
- **自动化**：Release 16 组全过；新增 mock 测试验证请求体/Authorization/JPEG data URL/工具/thinking/结果 apply/manual 保护/401/截断/无 key。

## 11. 阶段 22：外部打开动作的低权限诊断与兼容修复（2026-12-22）

- **用户症状**：原帖链接点击无反应；在文件夹中显示报 `explorer.exe 0xc0000142`；打开原图提示拒绝访问。
- **根因定位**：查询运行中 MeowGallery 进程 token integrity = Low (S-1-16-4096)，与 DSH 沙盒终端相同；Windows 会阻止低完整性进程启动资源管理器/默认浏览器/图片查看器（ShellExecute 返回 Access denied 或子进程 0xc0000142）。全权限诊断命令为 Medium (S-1-16-8192)。这是启动环境权限边界，不是 URL/文件路径错误，也不是版本库数据/API Key 问题。
- **修复**：新增 `ExternalActions`：token 完整性检测；Low 时不再给出晦涩错误，而是明确提示退出后从普通 Windows 资源管理器双击 `MeowGallery.exe`（勿从 DSH 受限终端启动）；Medium 时用 ShellExecute 为主，`%WINDIR%\explorer.exe` / `System32\rundll32.exe` 绝对路径和备用方式兜底；`/select` 使用绝对 explorer 路径、错误展开内层 Win32 原因。外链、打开原图、显示文件夹、OpenStreetMap、设置页打开数据目录全部接入；启动时 Low 状态也显示提示 toast。
- **验证**：WPF Release 0 errors；核心 16 组测试不变；旧 MeowGallery 进程确实为 Low integrity；重新打包后以 Medium Integrity 启动应用（全权限桌面进程）。记录见 [external-actions-qa-results.txt](external-actions-qa-results.txt)。

## 12. 阶段 23：发布包的 Low Mandatory Label 清理（2026-12-22）

- **反馈**：用户从 Windows 资源管理器直接打开 `dist\MeowGallery\MeowGallery.exe`，仍提示处于 DSH 低权限/沙盒环境。
- **复查**：`explorer.exe` 自身 token RID=0x2000 (Medium)，但从 Explorer 新启动的 MeowGallery PID21884 仍为 RID=0x1000 (Low)。`icacls` 确认 DSH 沙盒工作区根目录带有 `Mandatory Label\Low Mandatory Level:(OI)(CI)(NW)`，`dist`、`MeowGallery.exe`、zip 等全部继承 Low 标签；Windows 会按可执行文件标签以 Low 运行，所以只让用户从 Explorer 打开还不够。
- **修复**：把 `dist\MeowGallery`（递归，3092 项）及 zip 显式设为 `Medium Mandatory Level`；`scripts/build-release.ps1` 在发布/压缩后自动执行 `icacls /setintegritylevel`，若当前构建 shell 不能设置则显式警告。以 ShellExecute（等价 Explorer 双击）启动验证：新 PID22836 token RID=0x2000 (Medium)，主窗口正常。代码侧低权限提示保留。
