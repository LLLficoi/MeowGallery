# 测试与验收记录

验收日期：2026-12-18（Asia/Shanghai）  
环境：Windows 11（NT 10.0.22631），x64，20 逻辑处理器；.NET SDK 10.0.401；.NET Desktop Runtime 10.0.12；Windows 自带 SQLite `winsqlite3.dll` 3.43.2（支持 FTS5/JSON/RTREE/backup）。本机 NuGet 网络不可达，全部离线还原，无第三方 NuGet 包。

## 1. 自动化测试（Release，13 组）

命令：

```powershell
dotnet run --project tests/PicViewer.Core.Tests/PicViewer.Core.Tests.csproj -c Release
```

实际结果（原始输出见 [test-results.txt](test-results.txt)）：

```text
MeowGallery.Core tests
====================
  PASS  排序：自然名称与修改日期（升/降序）
  PASS  SQLite Catalog：Schema、快照/增量写、WAL、备份、锁与 Tag/FTS 基础
  PASS  配置区/数据区分离、bootstrap 指针与设置
  PASS  Windows 属性系统：拍摄时间、GPS、设备、方向
  PASS  缩略图与预览 v4：方向、透明、磁盘/内存缓存、目录切换、并发、取消
  PASS  图库生命周期：SQLite 增量扫描、稳定 ID、离线保留、重新定位、锁与备份恢复
  PASS  旧版 catalog.bin 自动迁移、缩略图键迁移与数据区整体复制
  PASS  单文件来源：只索引指定图片、复用、离线、重命名重定位、重叠回退与移除
  PASS  图库删除：仅移除索引、排除记录持久化、文件夹/单文件/重叠来源不复发
  PASS  标签系统：类型化标签库/无属性、人工Override/AI回写、持久化与JSON接口
  PASS  AI 队列/文件桥：新图片增量、桥接任务/结果、Override、取代/取消/失败与批量删除
  PASS  自定义标签库：配置校验/JSON 往返、按键保留分配、移除级联/版本、描述进 AI 任务
====================
Tests: 12 passed, 0 failed
```

各组覆盖的关键断言：

| 组 | 关键验证 |
|---|---|
| 排序 | `album 2`/`相册 2`/`IMG_2` 在自然升序中排在对应 10 之前，降序反转；修改日期升/降序，同日按名称确定性排序 |
| SQLite Catalog | 新建 store.json/数据库；StoreId 重开一致；全字段快照往返；delta 更新/删除/来源 last_seen；无变化心跳不升 revision；`quick_check`；备份/StoreLock/损坏识别；新库种子化 2 个标签类型、每类型恰一个无属性、带 description/name_en（Content、Photo、Close-up 等双语名）；`LoadTagLibrary` 返回 `builtin-v1` 与正确中英文名称/描述；`SaveTagAssignments` 写 manual 标签推进 revision，`LoadTagAssignments` 往返来源/值/时间戳/定义指纹；内存 FTS5 `MATCH` 可用；schema v1–v7→v8 自动升级：StoreId/来源/Folder或File Kind/图片/标签字段保留、种子化标签库、旧 tags 占位删除、`ai_tag_runs` 创建、v5→v6 添加 `tag_types.description`、v6→v7 添加 `image_tag_assignments.definition_hash` 并回填指纹、v7→v8 添加 `tag_types.name_en`/`tag_values.name_en`，内置中文名匹配的旧项回填 Content/Photo/Close-up/No close-up，再按含 name_en 的新算法重算全部 definition_hash；旧人工标签不算过期；`user_version=8` |
| 配置区/数据区 | `AppPaths.CreateForConfigRoot` 默认同根；bootstrap 指针生效且不改 ConfigRoot；`bootstrap.prev.json` 回退；主/备均坏回退默认位置；显式 `--data-dir` 隔离忽略指针；设置往返；旧版 settings 无 StartupCheckMode 默认 Background；损坏设置回退；路径大小写/前缀判定；`MEOWGALLERY_DATA_DIR` 优先于旧 `PICVIEWER_DATA_DIR` 且低于显式目录 |
| Windows 元数据 | 相机夹具：2025-08-16 14:32、31.230278/121.473611、海拔 12.5 m、Xiaomi 15 Ultra、ISO 100、640×400、来源相册 Camera；Orientation=6 显示宽高 240×400（Raw 400×240）；透明 PNG 320×200；损坏文件 MetadataRead=false 不崩溃；读取前后 SHA-256 与 mtime 不变 |
| 缩略图/预览 v4 | v4 键随 ImageId/mtime/方向变化；仅改 FilePath（模拟源目录重定位）键不变；与 v3 旧键不同；方向夹具缩略图四象限颜色（左上蓝、右上红、左下黄、右下绿）240×400；透明 PNG 缓存 `.png` 且 Alpha 0/255；内存命中、磁盘命中、计数；8 个并发相同请求只生成一次；损坏图 null 并计失败；清理后重建；`SetCacheDirectory` 后统计/清理/写入跟随新目录且旧目录保留；取消预览抛 `OperationCanceledException`；源文件哈希/mtime 不变 |
| 图库生命周期 | 首次 4 张（忽略 txt）4 次元数据读取、损坏图失败 1；ImageId/SourceId/RelativePath 均有效唯一；进度阶段含查找→校对→完成；第二实例被 StoreLock 拒绝；新实例从 SQLite 载入 0 次读取；未变化重扫 4 复用、0 读取、revision 不增；重复添加无副作用；改 mtime 仅重读 1 张且 ImageId 保留；新增/删除各只处理增量；离线保留旧记录、恢复后复用；`RelinkSourceAsync` 移动根后复用 4、0 读取、SourceId/ImageId/根更新；空目录重定位拒绝且不丢记录；重叠子来源去重；移除父来源后剩余图片 re-home 保留 ImageId 且不重读；移除最后来源清空记录；全程原图 SHA-256 不变（测试主动改 mtime 的相机副本除外） |
| 备份/恢复（生命周期内） | 修改文件 mtime 触发新修订后存在上一版 SQLite 备份；`Shutdown` 后写坏主库，新 LibraryService 自动从健康 `.prev` 恢复（`RecoveredFromBackup=true`、提示非空、ImageId 保留、revision=上一修订 2）；恢复后可再次正常打开；主+备份均坏→`StoreCorruptedException`，不静默空库，锁已释放 |
| v1 迁移与数据区复制 | 用旧 `CatalogStore` 生成 v1 夹具+旧 v3 缩略图文件；新 LibraryService 自动迁移 3 张/1 来源、元数据读取 0 次、`catalog.v1.bak` 保留、v4 缩略图文件名全部生成且旧键不遗留；重开 0 次读取、路径保持；真实解码生成 v4 缩略图；`StoreRelocationService` 复制到新根返回同 StoreId、至少 3 个缩略图、目标有效、`store.json`/`library.sqlite`/缩略图存在、旧数据区保留；bootstrap 指向新根后新 AppPaths/LibraryService 载入同 StoreId/3 张/0 次元数据读取，新目录缩略图磁盘命中且生成 0；非空目标与数据区内部目标拒绝 |
| 单文件来源 | 同目录 3 张图中只显式添加相机文件 → 图库/来源各 1，其它同级图片未加入；重复添加同一文件 `SourcesAdded=0`、不读元数据；重启载入 0 次读取、未变化重扫复用 1/0 读取；显式添加第二张只读新增 1；把所选文件改名后 `RelinkSourceAsync` 成功、`ReusedFromIndex=2`、0 读取、保留 SourceId/ImageId/更新显示名与相对路径；改 mtime 只重读 1 张且 ImageId 保留；文件离线保留 2 张并计 unavailable，恢复后 0 读取复用；显式加入包含目录后共 3 张，只读原先未加入的第三张（1 次读取），两个单文件记录复用；移除两个单文件来源后文件夹来源 re-home 保留原 ImageId、0 新读取；移除最后来源清空；原图 SHA-256 与未主动改 mtime 的同级文件 mtime 不变 |
| 图库删除（右键后端） | 根文件夹 3 张（含 sub/nested），再添加重叠 sub 来源仍 3 张；`RemoveImageAsync(nested)` 后仅 2 张，IsDeleted 的 ImageId 不再出现、原文件仍存在、revision 增加、来源仍 2；Rescan 后仍 2 张、TotalFiles=2、MetadataRead=0、元数据读取调用 0 新增；新实例初始化载入 exclusions 后仍 2 张、重扫仍 2/0 读取；移除 gallery 后 sub 中被排除的 nested 不出现（图片 0，仅剩 sub），再移除 sub 后 Sources=0/Images=0；重新添加 gallery 后 3 张全部恢复（删除来源级联清排除、3 次新读取）；添加 single/solo.jpg 为第 4 张，删除它后 3 张、该单文件来源从 `SourceRecords` 移除、原文件仍在、Rescan 仍 3 张且无新读取；重新添加同一 solo 成功并得到新 ImageId；删除文件夹普通图 rootA 后剩 3 张、Rescan 仍 3 张/无新增读取、原文件仍在；全程 4 个原文件 SHA-256 与 mtime 不变 |
| 标签系统 | 默认库 `builtin-v1`：2 类型（内容：照片/动画/截图/无；人物特写：无明显特写/足部/手部/胸部/无），每类型唯一无；初始无显式分配。人工设置 a 内容=照片、b 特写=无、b 内容=截图（3 条 manual，有时间戳）。AI 建议 6 条：a 内容(a 人工跳过)、a 特写=足部(0.83，应用)、b 内容(人工跳过)、b 特写(人工无跳过)、未知类型、未知图片 → `Applied=1,SkippedManual=3,Unknown=2`；a/b 人工值全不变，a AI 置信度 0.83，c 无建议仍无分配。第二遍 AI：a 特写 足部→胸部（confidence 1.7 夹到 1.0）、b 内容仍跳过、c 内容=截图（confidence -0.2 夹到 0.0）→ 2 applied/1 skipped；人工 a 特写=手部 后 AI 足部被跳过，a 保持人工手部。重启后库版本/2 类型/4 分配数保持，manual 标志、AI 置信度持久化。删除 a 后其标签级联移除、b 标签保留。JSON：`CreateJob` 输出 TagJob kind/库版本/2 类型每类无/3 图/路径/宽高/a 的 1 条 manual 现有标签；任务 JSON 往返 3 图；合法结果 JSON 解析 4 建议/0 错误 → 回写 `Applied=3,SkippedManual=1,Unknown=0`，a 内容保持人工照片、a 特写 AI 足部、b 内容 AI 截图、b 特写 AI 无；未知 value 结果 → errors>0 且返回空建议，库版本不一致 → errors>0；打标签/重启/接口后 3 张原图 SHA-256 不变 |
| AI 队列/文件桥与批量删除 | `AutoTagOnImport` 默认 false。首次 Add 3 图后复制 d.jpg 重扫：`ScanSummary.AddedImageIds` 仅返回 d 的 ImageId；再次未变化重扫返回 0。人工 a 内容=照片、b 内容=截图+特写=无；`queue.EnqueueAsync([a,b,c], batch-update)`：全人工覆盖的 b 被跳过，run ImageCount=2、skippedAllManual=[b]、台账 queued；outbox job `runId/reason=batch-update`、2 图 (a,c)、2 类型。合法结果（a 内容 animation 被 manual 跳过 + a 特写 foot + c 内容 screenshot + c 特写 none）→ `PollAndApplyAsync` AppliedThisPoll=1、Queued=0、Failed=0；台账 applied/appliedCount=3/skippedManual=1/unknown=0；a 内容仍 manual 照片、a 特写 AI 足部、c 内容 AI 截图、c 特写 AI 无；outbox/inbox 文件移入 processed/<runId>/job.json+result.json；再次 poll 不重复应用、revision 不变。新 run r2 与 r1 重叠 c → r1 status superseded、r1 outbox 归档 superseded；写入 r1 旧结果被忽略且不改 c；r2 结果 c 内容 animation 应用成功（AI 可更新旧 AI）。r3 结果 content=bogus → FailedThisPoll=1、r3 failed、error 含 bogus、c 内容仍 animation；failed/<r3>/error.txt+result.json 存在。autoRun(c)+manualRun(d)→取消返回 1，仅 autoRun cancelled，manualRun 仍 queued，GetSummary.Queued=1/GetQueuedImageIds 含 d。批量删除独立库 3 图：`RemoveImagesAsync([a,b,新的Guid])` Requested=3/Removed=2/Missing=1；剩 1 图、revision 只 +1；被删图标签分配移除；重扫仍 1、不恢复；原文件均存在且 SHA-256/mtime 不变。 |

| 自定义标签库与过期 | JSON 编解码往返保留类型/名称/值/description；校验拒绝重复类型 key、缺少/多个 isNone、重复值名称、非法 key、只有“无”的类型。以当前 `content/closeup` 人工+AI 分配为基础：新增 `scene`（indoor/outdoor/none），同时重命名/改说明 `content` → preview AddedTypes=1/AddedValues=3/RemovedAssignments=0/**ExpiredAssignments=1/ExpiredManualAssignments=1**，属于需确认的破坏性/过期变更；应用后 `custom-` 新版本、3 类型，`content.TypeId/photo.ValueId` 保留、旧人工 content 分配仍在 DB 但 `IsAssignmentExpired`（不进入 job existingTags、不算有效 Override），未修改的 AI closeup 仍有效；`ApplyAiTagSuggestionsAsync(content=animation)` 清除过期旧人工并写入当前定义指纹的 AI 标签。AI 可标记 `scene=indoor`。移除 `indoor` 加 `studio`：preview RemovedValues=1/AddedValues=1/RemovedAssignments=1/RemovedManual=0，应用后该值/AI 分配级联消失，已刷新的 content AI 仍有效；`CancelQueuedRunsForLibraryChangeAsync` 把 queued run 标 cancelled+原因并归档 superseded；仅保留 scene 时（先设人工 content photo）preview RemovedManualAssignments=1、RemovedTypes=2，应用后旧类型分配全部删除；恢复 `builtin-v1` 成功。再验证**值显示名称**修改：设 content photo 与 closeup foot 均为人工，只把 closeup 的 `foot` 名称改“足部特写” → preview RemovedAssignments=0/ExpiredAssignments=1/ExpiredManualAssignments=1；应用后 content photo 人工仍有效，closeup foot 过期；`CreateJob` 只带仍有效的 content 人工标签；`ApplyAiTagSuggestionsAsync(closeup=foot 新名)` 清除过期 closeup manual 并写有效 AI 标签，content 人工保持不变。另 v6→v7 迁移测试验证 `definition_hash` 回填且旧人工分配不过期。 |

### 测试夹具

- `tests/fixtures/DCIM/Camera/IMG_20250816_143200.jpg`：640×400，含拍摄日期、GPS、海拔、Xiaomi 相机、ISO。
- `tests/fixtures/orientation6.jpg`：400×240 四象限原图，EXIF Orientation=6。
- `tests/fixtures/alpha.png`：320×200 透明底 PNG。
- `tests/fixtures/corrupt.jpg`：扩展名合法但内容非法。

夹具由 [generate_fixtures.py](../tests/fixtures/generate_fixtures.py) 用 Pillow 确定性生成；只有开发测试夹具时需要 Pillow。

## 2. AppViewModel 存储流程 QA（临时 WPF STA 验证程序）

使用 Release 构建的 `MeowGallery.dll` 和核心库，在 STA Dispatcher 线程上实际调用 `AppViewModel`（程序放在 `.scratch/StorageQa`，不属于交付物，验收后清理）：

1. 初始化默认 ConfigRoot：建立 SQLite、`IsStorageReady=true`；通过 `AddFoldersAsync` 添加 4 个演示来源，30 张照片。
2. `RelocateStoreAsync` 到另一目录：`DataLocationDisplay` 切换、StoreId 短码不变、仍 30 张、旧根 `library.sqlite` 保留、`bootstrap.json` active/previous 正确、当前选中照片 ImageId 保持、缩略图服务目录变为 `<target>\thumbnails`、`CanRestorePreviousStore=true`。
3. `RestorePreviousStoreAsync`：回到默认根、30 张、bootstrap active/previous 对调。
4. `SwitchToExistingStoreAsync`：切回目标根、30 张；`CreateNewStoreAtAsync` 到第三处新空库：当前 0 张、有效 SQLite/store.json、旧根仍保留；再切回现有目标根仍 30 张。
5. 模拟重启时自定义数据盘缺失：bootstrap 指向不存在目录 → `HasStorageError=true`、`IsStorageReady=false`、不显示空状态、错误标题/说明非空；`RetryStorageAsync` 仍失败；`RecoverWithDefaultStoreAsync` 回到默认有效库并显示 30 张。
6. 损坏默认根主库及备份后重启 → 进入恢复；`RecoverWithDefaultStoreAsync` 显式新建空库成功，`IsStorageReady=true`、0 张，旧损坏文件被改名为 `library.sqlite.corrupt-*` 保留而非删除。

结果：**STORAGE QA PASS**（42 行逐项输出见 [storage-qa-results.txt](storage-qa-results.txt)，所有 Check/Equal 通过）。

### 单文件导入 Release 自检（阶段 8 增补）

`samples/demo-gallery/城市` 有 5 张同级图片。用 Release `MeowGallery.dll --data-dir <隔离目录> --add-file <...>/城市/天台日落.jpg --self-test <报告>` 启动：

- 自检报告：`photoCount=1`、`sourceCount=1`、`selectedFile=天台日落.jpg`、`previewLoaded=true`、`scanning=false`、`storageReady=true`、`indexSummary=已索引 1 张照片`，退出码 0。说明只把所选的一张加入，没有自动加入同目录其余 4 张。
- 以同一数据目录不带 `--add-file` 重启并等待后台校对完成：`photoCount=1`、`sourceCount=1`、`storeRevision=修订 2`、`scanning=false`、`backgroundCheckPending=false`，仍仅一张且已从 SQLite 载入。
- `--capture-ui` 单文件数据目录截图裁剪为 07-single-file.png（1525×923）：侧栏显示图片图标 + 文件名 `天台日落.jpg` + 计数 1，主区域 1 张，Toast“已添加 1 个来源 · 1 张照片 · 新读取 1 张”。核心自动化也验证了 schema v1→v3 升级、单文件重命名定位、离线、重叠 re-home 与移除。

### 右键删除 QA（阶段 9，临时 WPF STA 验证程序 `DeleteQa`）

使用 Release `MeowGallery.dll` 在 STA Dispatcher 上真实执行 `MainWindow`/`AppViewModel`（原始输出见 [delete-qa-results.txt](delete-qa-results.txt)，25 行）：

- `AppViewModel.AddFoldersAsync` 添加 3 张（a.jpg/orientation/b.png），`AddImageFilesAsync` 添加独立单文件 solo.jpg → 4 张；单文件来源侧栏计数 1。
- `RemovePhotoAsync(b.jpg ImageId)` 返回 true；`Photos` 刷新为 3、原文件仍存在；`RescanAsync` 后仍 3 张，被删 ImageId 不再出现。
- `RemovePhotoAsync(solo ImageId)` 返回 true；`Photos` 变为 2；`Sources` 从 3 项（全部 + 文件夹 + 单文件）变为 2 项（单文件来源移除）；原文件仍存在。
- 真实 `MainWindow.Show()`：`GridListBox` 首行已实现 `Button` 卡片的 `DataContext=PhotoItemViewModel`，`ContextMenu` 非空且可 `IsOpen=true`；菜单项启用、标题包含所点正确文件名、`Tag` 携带正确 PhotoItemViewModel，右键使 `SelectedPhoto` 变为该照片；`PhotoListBox.ContextMenu` 也已绑定（`x:Shared=False` 菜单实例共享安全）。
- 结果：**DELETE QA PASS**；原文件哈希/mtime 与“仅删索引、不复发”的深层断言由核心第 9 组覆盖。

### 标签系统 QA（阶段 10，临时 WPF STA 验证程序 `TagQa`）

使用 Release `MeowGallery.dll` 在 STA Dispatcher 上实际操作 `AppViewModel`/真实 `MainWindow`（28 行 PASS，原始输出见 [tag-qa-results.txt](tag-qa-results.txt)）：

- 添加 3 张夹具后 `SelectedPhotoTags` 有 2 个类型行（内容/人物特写）；未标注时选中该类型的“无”，来源 `未标注`；`TagFilters` 有 2 组，默认选中“全部”。
- `SetPhotoTagAsync(内容, 照片)` 后右侧行 `IsManual=true`、来源 `人工 · Override`、选中照片；另为 b.jpg 人工设内容=截图 同样显示 Override。
- `SetTagFilter(内容,照片)` → 只剩 a.jpg 1 张；设回全部 → 3 张。设 `人物特写=无` → 未标注的 3 张全匹配（默认无）；给 b.jpg 人工设特写=足部 后，b 从“无”筛选消失（剩 2 张），切到“足部”筛选只剩 b.jpg；右侧显示 b 特写人工。
- 组合筛选 `内容=照片 AND 人物特写=足部` → 0 张；`ClearTagFilters` 后 3 张全部恢复、各组回到“全部”、`HasActiveTagFilters=false`。
- 真实 `MainWindow.Show()`（新标签区与筛选控件绑定）可见、加载 3 张、无异常。结果：**TAG QA PASS**。

### AI 标签 CLI 接口端到端（Release，隔离 `--data-dir .scratch/tag-qa-run/config`）

- `--export-tag-job job.json --tag-report report.json` 退出码 0，报告 `libraryVersion=builtin-v1,typeCount=2,imageCount=3`。UTF-8 读取 job：内容类型值 `photo=照片, animation=动画, screenshot=截图, none=无`；人物特写类型值 `no_closeup=无明显特写, foot=足部, hand=手部, chest=胸部, none=无`；3 张图路径/尺寸/现有标签正确（a.jpg `content=photo(manual)`；b.jpg `content=screenshot(manual), closeup=foot(manual)`；c.png 无）。
- 由 job 生成结果 JSON，为每张图给 content+closeup 建议；`--apply-tags result.json --tag-report apply-report.json` 退出码 0，报告 `ok=true, applied=3, replacedAi=3, skippedManual=3, unknown=0, libraryVersion=builtin-v1`。再次导出：a.jpg `content=photo(manual), closeup=foot(ai)`；b.jpg `content=screenshot(manual), closeup=foot(manual)`（AI 建议 photo/hand 均被人工 Override 跳过）；c.png `content=animation(ai), closeup=none(ai)`。说明 AI 写回可更新未人工覆盖的类型、不能覆盖人工。
- 把结果中的 content value 改为 `bogus` 再次 `--apply-tags`：退出码 1，报告 `ok=false,errorType=InvalidDataException,error="结果校验失败：\n未知标签值：content/bogus（图片 …）"`；非法结果整批不写入。
- `TaggingJobCodec.ToSuggestions` 的库版本不一致/未知别名错误、任务和结果 JSON 往返等另由核心第 10 组覆盖。

### AI 自动标签与批量操作 QA（阶段 11，临时 WPF STA `AiQa`，48 行 PASS）

原始输出见 [ai-qa-results.txt](ai-qa-results.txt)。使用 Release `MeowGallery.dll`/`PicViewer.Core.dll`，真实 WPF `Application` 资源 + `AppViewModel` + 真实 `MainWindow` + `StorageSettingsWindow`（STA Dispatcher）：

- **偏好**：新 VM `AutoTagOnImport=false`，队列状态 `AI 标签队列：空闲`；设置 true 后 `settings.json` 已写且重新 `SettingsStore.Load()` 为 true；第二个新 VM 仍默认 false。
- **自动导入队列**：开关 true 后 `AddFoldersAsync` 加 3 张 → `AiQueueStatusText` 变为 `AI 标签：等待 1 个任务 · ...`；`StoreRoot\ai-bridge\outbox` 有 1 个 job，JSON `reason=auto-import`、`images.Count=3`、`runId` 存在；选中图 `SelectedPhotoAiPending=true`。
- **等待期间人工 Override**：选中 a 用 `SetPhotoTagAsync` 设内容=照片（真实 UI 徽标 `人工 · Override`）；按 job 的 runId 写 inbox 结果（a/b/c 内容 animation/screenshot/animation + 特写 foot/foot/none）→ 约 2 秒轮询后状态含 `已应用 1`、pending false；a 内容仍 `人工 · Override`/照片，a 特写 `AI`/足部；b 内容 `AI`/截图；`SelectedPhotoTags` 来源/值正确。关闭开关等由核心/队列单测覆盖。
- **通用批量选择**：`ToggleBatchMode` true，`BatchActions.Count=2`（update-ai-tags/delete-from-library）；`SelectAllVisibleBatch` 选 3 张并同步每项 `IsBatchSelected`；`ClearBatchSelection` 清零并复位；`ToggleBatchPhoto(a/b)` 得已选 2 张/`已选 2 张`；`ExecuteBatchActionAsync("update-ai-tags")` 后退出批量，`AiQueueStatusText` 含等待 1 个任务、已应用 1；outbox 新增 1 个 job `reason=batch-update`、恰好 a/b 两张，证明通用动作只入队不直接写标签。
- **开关关闭无自动任务**：第二个 VM `AutoTagOnImport=false` 添加 3 张 → outbox 不存在/0 个 job。
- **真实 UI 绑定**：真实 `MainWindow`（新批量按钮/CheckBox/操作条 XAML）打开可见；真实 `StorageSettingsWindow`（新“标签与 AI”区块、checkbox/队列状态）打开可见。
- **批量删除**：第二个 VM 批量模式选中 a/b，`ExecuteBatchActionAsync("delete-from-library")` → 3 张剩 1（c.png），批量模式退出且选择清零；a/b/c 原文件仍在；`RescanAsync` F5 后仍 1 张（排除持久化）；删除自身只移除索引、不改原图。

### DSH CLI 内置处理器 QA（阶段 12，真实 DSH 0.3.0-rc.4，`DshQa` 19 行 PASS）

原始输出见 [dsh-qa-results.txt](dsh-qa-results.txt)。临时 WPF STA 程序引用 Release `MeowGallery.dll`/`PicViewer.Core.dll`，`DSH_HOME` 指向隔离 `.scratch` home（含当前 DSH 登录凭据副本，测试结束清理），真实启动 `DeepSeek Harness.exe` 的 `@deepseek-ai/dsh/lib/bin.js --profile headless`：

- `AutoTagOnImport=true`、`AiDshHome=<隔离 home>`；初始化后 `DshCliStatusText = DSH CLI：可用 · deepseek-account/deepseek-flash · 使用当前 DSH 登录`。真实 `MainWindow` 与 `StorageSettingsWindow`（新 DSH 状态行）可见。
- 添加 `天台日落.jpg` 1 张 → 自动入队 → 内置 worker 自动处理 → `AI 标签：等待 0 个任务 · 已应用 1 · 失败 0`；右侧标签 `内容=动画（AI）`、`人物特写=无（AI）`；pending 徽标清除、outbox 为空（真实 DSH CLI 用 `read_image` 读取图片并返回 JSON，而非手工写入结果）。
- 人工设置内容=照片（`人工 · Override`）；通过同右键路径 `EnqueueAiTagUpdateAsync([id], single-update)` 触发第二次 DSH 运行 → `已应用 2 · 失败 0`；内容仍为人工照片（AI 不能覆盖 Override）、原图只读；pending 清除、outbox 无残留。
- 真实 DSH worker 隔离子进程：`--permission-mode read-only --approval-policy never`；生成的 patch 启用 DSH 保存登录，模型 `deepseek-account/deepseek-flash`，会话落盘在 `ai-bridge\dsh-cli\sessions`。

### 自定义标签库 QA（阶段 13，临时 WPF STA `CustomQa`，36 行 PASS）

原始输出见 [custom-qa-results.txt](custom-qa-results.txt)。使用 Release `MeowGallery.dll`/`PicViewer.Core.dll`、真实 `MainWindow`、`StorageSettingsWindow`、`TagLibrarySettingsWindow`：

- 初始标签库 2 类型；打开新的 `TagLibrarySettingsWindow` 可见，`Editor` 预填 `builtin-v1`/`content`/`description` JSON；`VersionText` 显示 `当前生效版本：builtin-v1 · 2 个类型 · 9 个值`；真实设置窗口可见（含“编辑标签库…”按钮）。
- 用与保存按钮相同的 VM 路径预览并应用新增自定义类型 `quality`（画质）：`hd` 高清、`normal` 普通、`none` 无（`isNone=true`），description 为“按图像清晰度判断…”；preview AddedTypes=1、AddedValues=3、非破坏性；应用后 `CurrentTagLibraryVersion=custom-20261219-070055-4aac`，3 类型；侧栏 `TagFilters.Count=3`、右侧新增“画质”行默认 `未标注`/选中“无”；自定义值出现在右侧和筛选；description 持久化并能在重开的编辑窗口 JSON 中看到。
- 通过单张 `single-update` 入队，真实 DSH CLI 0.3.0-rc.4 使用自定义标签库和类型说明跑通：`AI 标签：等待 0 个任务 · 已应用 1 · 失败 0`；右侧三行 `内容=动画（AI）`、`人物特写=无（AI）`、`画质=高清（AI）`——证明新类型被动态传给 DSH 提示词并写回；pending 清除、outbox 空。
- 核心第 12 组另覆盖 JSON 校验错误、按 key 保留 ID 和人工/AI 分配、移除值/类型级联、变更 preview、queued run 取消、恢复内置默认。

### DSH CLI EPERM 修复 QA（阶段 13 后续，临时 WPF STA `DshFixQa`，14 行 PASS）

原始输出见 [dsh-fix-qa-results.txt](dsh-fix-qa-results.txt)。

- **失败日志**：用户 `dist\MeowGallery\Data\ai-bridge\failed` 三次 `single-update` 的 `error.txt` 都是 `DSH CLI 退出码 1：code: 'EPERM', syscall: 'mkdir', path: '%USERPROFILE%\.dsh\profiles\headless'`（job 均 `builtin-v1`、单图）；不是模型/登录/图片错误。
- **根因**：旧 worker 的 effective `DSH_HOME` 是用户 `.dsh`，DSH CLI 第一次要在此创建 `profiles\headless`；受限启动上下文不能写该目录。修复后 worker 使用 `StoreRoot\ai-bridge\dsh-cli\home` 作为实际 DSH_HOME，从源 `.dsh` 只读同步 `.credentials.yaml`，headless profile/sessions/attachments 全在应用自己的可写目录。
- **回归验证**：QA 在同一受限进程（此前已实测该进程 `New-Item .dsh\profiles\__probe` 被拒绝）把 `AiDshHome` 指向真实 `%USERPROFILE%\.dsh`，真实 DSH CLI 0.3.0-rc.4 跑通单张 `天台日落.jpg`：`AI 标签：等待 0 个任务 · 已应用 1 · 失败 0`，得到 `内容=动画（AI）`、`人物特写=无（AI）`；断言 `ai-bridge\dsh-cli\home\.credentials.yaml` 存在、`home\profiles\headless\cordis.yml` 存在、`ai-bridge\dsh-cli\sessions` 下有会话 artifact（`session.v4.jsonl.zstd`），而用户 `~/.dsh/profiles` 仍只有 `desktop`（未改动）；未产生新的 failed 任务。
- 旧 failed 记录不会自动重试；更新发布包后重新右键“更新 AI 标签…”即可。核心 12 组测试在该修复后重跑通过。

### 结构化标签库编辑器与过期 QA（阶段 14，临时 WPF STA `TagExpiryQa`，45 行 PASS）

原始输出见 [tag-expiry-qa-results.txt](tag-expiry-qa-results.txt)。

- **结构化编辑窗口**：真实打开 `TagLibrarySettingsWindow`；`DataContext` 为 `TagLibraryEditorViewModel`，初始 2 类型、9 值、`content` 默认选中，值行显示 key/名称，恰有一个单选“无”；`VersionText` 显示 `builtin-v1 · 2 个类型 · 9 个值`。用窗口内真实 `AddTypeButton`/`AddValueButton` 按钮点击执行事件处理器：添加 `quality`（画质）类型 → 改为 `hd` 高清、`normal` 普通、`none` 无（三个值只有一个 none）；同时将 `content` 的 `photo` 值显示名改为“实拍照片”。结构化草稿通过 `TagLibraryRules.Validate`，并生成新截图 09-tag-library-editor.png（1060×860，左侧类型列表、右侧类型/值编辑、description、无单选、上移/下移/删除）。
- **过期预览/应用**：新增 quality 类型（AddedTypes=1/AddedValues=3）；改值名使 `ExpiredAssignments=1`、`ExpiredManualAssignments=1`、`RemovedAssignments=0`；`HasDestructiveChanges=true`。应用后 3 类型；右侧内容行 `IsExpired=true`、来源 `过期 · 待更新`、`IsManual=false`/`IsAi=false`、有效选中值为“无”，tooltip 说明下次更新清理；侧栏新增画质组（高清/普通），旧内容值名更新为“实拍照片”；把筛选设为 content=实拍照片时 `Photos.Count=0`（过期不算该值），清除筛选恢复 1 张。
- **下一次真实 AI 更新**：应用后 DB 仍可查到该图的过期 content 人工 tombstone（`IsAssignmentExpired=true`）；通过 VM `EnqueueAiTagUpdateAsync(single-update)` 调用真实 DSH CLI，`已应用 1 · 失败 0`，右侧三行 `内容=动画（AI）`、`人物特写=无（AI）`、`画质=高清（AI）`；旧过期人工已被清除；DB 恰好 3 条分配，全部不过期且 `DefinitionHash` 非空。至此验证“内容修改视作删除 → 过期 → 下次更新清除并重标”。
- **核心测试**：Release 12 组全部通过；第 12 组含上述过期断言、v6→v7 指纹回填迁移、删除值/类型级联、queued run 取消、恢复内置默认等。新增截图后总数 9 张（旧 `CustomQa` 36 行为阶段 13 JSON 窗口历史记录）。

### 双语标签显示 QA（阶段 15，临时 WPF STA `BilingualQa`，45 行 PASS）

原始输出见 [bilingual-qa-results.txt](bilingual-qa-results.txt)。

- **结构化双语配置**：真实 `TagLibrarySettingsWindow` 加载 `内容/Content`、`照片/Photo`；点击真实 Add Type / Add Value 按钮，把新类型编辑为 `quality / Quality`，值 `hd / 高清 / HD`、`normal / 普通 / Normal`、`none / 无 / None`；把 `photo` 改中文“实拍照片”+英文“Real Photo”。验证所有类型/值 key 均为 ASCII 英文；新窗口截图 09-tag-library-editor.png（1160×880，三列 key/中文名/English name）。
- **中文模式**：应用后右侧 `内容` 行过期显示“过期 · 待更新”、选中“无”；选项中文“实拍照片”；左侧筛选“内容/画质”，值“全部/实拍照片/高清/普通”；头部“标签筛选/标签/人工选择即 Override/清除”保持中文。
- **EN 模式**：主窗口顶栏“标签显示 中文 / EN”`SegmentedRadioStyle` 分段单选；`vm.IsEnglishTagDisplay=true` 后右侧行 `Content`、`Close-up`、`Quality`，值 `Real Photo/Animation/Screenshot/None`、`HD/Normal/None`，过期徽标 `Expired · Pending update`；左侧 `Tag filters`、组名 `Content/Close-up/Quality`，选项 `All/Real Photo/...`；标题/提示 `Tags / Manual choice = Override / Clear / AI tagging is queued…`；`settings.json` 写入 `TagDisplayLanguage=en-US`；切回中文变为 `zh-CN` 并恢复中文。截图 10-tag-display-english.png（1540×960）展示 English 标签界面（应用其它 chrome 未完全英文，见限制）。
- **再次切 EN + 真实 DSH 更新**：对已过期旧人工标签的图执行 single-update → `已应用 1 · 失败 0`；右栏显示 `Content=Animation（AI）`、`Close-up=None（AI）`、`Quality=HD（AI）`；DB 3 条有效分配，无过期 tombstone，全部有当前 hash；全部库类型/值 `name_en` 非空，全部值 key 是 ASCII 英文。证明双语名/切换与过期+下次更新清理兼容。
- **核心测试**：Release 12 组通过；补充 JSON codec 往返 `NameEn`、拒绝同类重复英文显示名、v7→v8 迁移回填内置英文名并按含 nameEn 新哈希重算（旧人工标签不过期）。

### v8 旧库升级误报“损坏”修复 QA（阶段 15 后续）

- 用户实际数据为 schema v6（585 张图，14 条分配在 backup/current，最新快照 rev19 有 16 条）；SQLite `PRAGMA integrity_check` 所有主文件/快照均 `ok`，但启动新版本报“图库索引无法读取”并生成 `library.sqlite.corrupt-*`。
- 诊断 harness 对真实 `library.sqlite` 副本调用 `SqliteCatalogStore.OpenExistingStore()`，捕获内层错误 `no such column: name_en`，栈为 `BackfillAssignmentDefinitionHashes` ← `UpgradeSchema`（v6→v7 分支）。原因是阶段 15 给定义哈希加入 `NameEn` 并让 backfill 查询 `name_en`，但该 backfill 被放在 `<7` 分支，早于 `<8` 分支添加 `name_en` 列。随后 `StoreCorruptedException` 触发从同版本备份恢复→同错→被当作损坏。
- 修复：`<7` 分支只加 `definition_hash`，不在添加 `name_en` 前 backfill；唯一 backfill 放到 `<8` 分支（加两列 name_en → 回填中/英文名 → 清空并按含 nameEn 新算法重算全部 definition_hash）。所有旧库都会走过 `<8`。测试模拟 v5/v6 时真实删除 `name_en` 列（v5 还删 description；v5/v6 都删 definition_hash），Release 12 组通过。
- 真实副本回归：修复后的 Core 打开原始 rev18 schema6 → `OPEN OK`、user_version 8、`integrity_check=ok`、revision18、14 条分配、hash 无空值；打开最新 rev19 snapshot → `OPEN OK`、user_version8、revision19、16 条分配、hash 无空值、所有中英文名回填。修复包自检另见发布记录。

### builtin-v2 标签库升级 QA（阶段 16，`TaxonomyQa` 40 行 PASS）

原始输出见 [taxonomy-qa-results.txt](taxonomy-qa-results.txt)。

- **真实库快照自动升级**：对当前 585 张图、schema v8、`tag_library_version=builtin-v1`、revision 23 的 SQLite 做一致性备份并在隔离数据区运行 Release Core 的 `LibraryService.InitializeAsync`：版本自动变 `builtin-v2`、revision=24、3 个类型；content 11 值（旧 `animation/screenshot` 不存在，新增 10 个画面类别+`none`），closeup 10 值（旧 5 值+legs/thighs/hips/armpits/navel），rating 4 值（`general` 全年龄 / `suggestive` 色图 / `explicit` 黄图 / `none` 无法判断）；原 24 条 AI 分配中旧 `animation` 10 条级联移除，剩 14 条全部过期、无 active 标签；之后对新场面值（`illustration/legs/suggestive`）写回真实图：3 条生效 AI 标签且旧过期行清除，其他图片仍保留待下次更新清理的过期 tombstone。
- **全新 WPF + 真实 DSH**：用 Release `MeowGallery.dll` 新建图库 → 版本 `builtin-v2`、3 类型；打开真实 `MainWindow`、加 1 张 demo 图，右侧显示 `内容/人物特写/内容分级` 三行并可见“腿部/肚脐/色图”等新选项；single-update 真实 DSH CLI 0.3.0-rc.4 → `已应用 1 · 失败 0`；三行均 AI：`内容=插画(AI)`、`人物特写=无(AI)`、`内容分级=全年龄(AI)`；右侧新内容选项和左侧 rating 筛选组均可见。
- **核心测试**：Release 12 组通过；新增 builtin-v2 默认 3 类型/值集合检查、builtin-v1→v2 自动升级（实际旧值/描述/expired 重标）断言；旧测试值改为 `illustration`、`ui_screenshot`；全人工跳过加入 rating manual。
- 说明：用户审核没有保留人数/性别/发色/发型/瞳色/表情，也没有第二批场景/画风/氛围/姿态/题材/文字语言；服装、配饰等多标签类型本次不做，下一步先扩展多标签类型功能。rating 的 `none` 为必须的“无法判断”，不是第四档；英文 key/name 为 user-approved 的 `general / suggestive / explicit`（英文显示名 General / Suggestive / Explicit）。

### 多选标签类型 QA（阶段 17，`MultiTagQa` 80 行 PASS）

原始输出见 [multitag-qa-results.txt](multitag-qa-results.txt)，截图 11-multi-select-tags.png。

- **真实 v8→v9 迁移**：对实际 585 图、schema v8、`builtin-v2`、revision 24、14 条过期 tombstones 的 `library.sqlite` 做一致性快照 → Release Core `LibraryService.InitializeAsync` → 仍为 585 张图，revision 24，3 个类型仍全为单选，14 条旧过期分配原样保留（未误删/未误过期 activetag）。
- **核心测试**：Release 13 组全过（原 12 组 + 新 `TestMultiSelectTags`）。覆盖：多选类型添加/JSON roundtrip/job MultiSelect tag；人工 `SetImageTypeTagsAsync` 写两条并按 triple 主键持久化；Toggle 追加/移除/移除最后回落 none/点击 none 只选 none；none+正选写入被拒；AI `ApplyAiTagSuggestionsAsync` 写同类型两个值、改判 none 替换旧两行；人工多选 freeze 整个类型（AI 增删均跳过，existingTags 两条 manual）；`ToSuggestions` 接受多选多值、拒绝多选 none+正选/单选多值/重复值；实际 `AiTagQueueService` 轮询 `ApplyAiTagRunResult` 写入并再次替换多选 AI 集合；只改 maid 名称时 sailor 仍有效、maid 过期，下次 AI 更新重写两条；v7→v9 模拟旧单主键重建后 user_version=9、multi_select 列、主键三列、旧标签未过期。
- **全新 WPF + 真实 DSH**：新建图库、3 张 demo 图；通过 VM 添加自定义多选类型 `scene_elements`（sky/building/night/water/none，非内置）；右侧多选行默认 none 未标注（Checkbox 模式），点击 sky→建筑→取消天空→移除最后正选回落无→点击无→点击天空，徽标变人工 Override，SQLite 只存一条当前 manual sky；b 人工 building；筛选 sky→仅 a，sky+building→a+b（同类型 OR），只 building→仅 b，Clear→3 张；`TagLibrarySettingsWindow` 真实显示选中类型的“允许多选”复选框 `IsChecked=true`；真实 DSH CLI（single-update）返回 `scene_elements=天空 / 建筑 / 夜色 / 水面` 四个 AI 值，DB 中 c 的该类型写入 4 条 `assigned_by='ai'` 行，`已应用 1 · 失败 0`。
- **说明**：`MultiTagQa` 的 `scene_elements` 是 QA 临时自定义类型；默认 built-in-v2 的 content/closeup/rating 仍单选，未加内置服装/配饰多选类型。多选人工 Override 是类型级冻结：只要该类型有任一有效 manual 行，AI 不会增删该类型的任何值。筛选同类型 OR、跨类型 AND。

### builtin-v3 内置 P0+P1 多选词表 QA（阶段 18，`BuiltinV3Qa` 72 行 PASS）

原始输出见 [builtinv3-qa-results.txt](builtinv3-qa-results.txt)，截图新增 12-builtin-v3-tags.png。

- **真实 v2→v3 自动升级**：对实际 585 图、schema9、builtin-v2、rev24、14 条旧过期 tombstones 的一致性 SQLite 快照跑 Release Core `LibraryService.InitializeAsync`：自动变为 `builtin-v3`、revision **25**、类型 **11**（原 content/closeup/rating 仍单选；8 个新类型全部 MultiSelect=true）；值数 outfit 29 / accessories 24 / character_features 10 / pose_action 24 / props 15 / scene 22 / theme 18 / adult_elements 23（均 positive+none）；14 条旧分配原样保留且仍全部过期（旧 3 类型定义未改，hash 不变）。合计值 25+165=190。
- **核心测试**：Release 13 组全过；默认与 schema 迁移类型计数升 11；新增 8 个内置多选类型的存在/名字/英文名/值数/各一 none/description 多选规则断言；新增 v1→v3 与 v2→v3 自动升级（`IsPristineLegacyV2` 只匹配旧 3 种子、旧手工 photo 标签保持有效、AI 写入新 outfit 两值）；自定义测试的旧 key `outfit`/`scene` 改名 `outfit_test`/`scene_test` 避免与内置冲突；全人工跳过 b 对全部 11 类型设置 manual；其余通用多选回归保持通过。
- **全新 WPF + 真实 DSH**：新建图库、2 张 demo 图，初始即 `builtin-v3` 11 类型；右侧 11 行=8 多选 Checkbox 行 +3 单选，sidebar 11 组；内置 outfit 初始显“无”；点击 `sailor_uniform`+`maid` 写入 SQLite 两条 manual outfit 行、右侧两个高亮、人工 Override；取消/恢复水手服切换正确；筛选 outfit  sailor/OR/Clear 正确；编辑器加载 11 类型且 `outfit.MultiSelect=true`、BuildTypes 保留。对 b.jpg 真实 DSH single-update 返回全部 11 类：`内容=插画 AI / 人物特写=无 AI / 内容分级=全年龄 AI / 服装=无 AI / 配饰=无 AI / 角色特征=无 AI / 姿势与动作=无 AI / 道具=车辆/交通工具 AI / 场景元素=户外·天空·日落/黄昏·水面/海·城市/街景 AI（5 个同类型值，分别 5 条 DB 行） / 主题与世界观=现代 AI / 成人元素=无 AI`；各多选类型 DB 当前 AI 行数与 UI 选中数一致，已应用1失败0；a 的手工 outfit 双选保持。job JSON 含 11 类型、8 multiSelect=true/3 false、instructions 含 multiSelect 规则。
- **边界**：所有 key/中文/英文/description 按用户“P0 和 P1 都加一下”采用上一轮清单；本次仍不添加人数/性别/发色/发型/瞳色/表情/画风/氛围/文字语言等；`adult_elements` 为 P1 显式成人元素词表，默认存在，若以后想删可整类移除（修改类型会按其人工/旧分配过期规则处理）。无 schema 变更（仍 v9）。

### builtin-v4 closeup 多选 + foot_decor QA（阶段 19，`BuiltinV4Qa` 90 行 PASS）

原始输出见 [builtinv4-qa-results.txt](builtinv4-qa-results.txt)，新截图 13-builtin-v4-closeup-foot-decor.png。

- **真实 populated v3→v4 自动升级**：对实际 585 图、schema9、builtin-v3、rev30、75 条分配（升级前计算 62 active / 13 expired）的一致性快照跑 Release Core：`builtin-v4`、rev31、12 类型（content/rating 单选 + 10 多选）；closeup 10 值(9+none)/MultiSelect true；foot_decor 18 值(17+none)：棉袜/黑丝/白丝/其他颜色丝袜/过膝袜/吊袜带/足袋/裸足/高跟鞋/玛丽珍鞋/乐福鞋/运动鞋/靴子/凉鞋/拖鞋/木屐草履/其他鞋/无；accessories 18 值(17+none) 且旧 stockings/thighhighs/pantyhose/garter_belt/boots/high_heels 6 键不再存在。升级后未受影响类型 active 50 条完全保留（同 ImageId/TypeId/ValueId 集合）；closeup/accessories 无 active（说明/多选/值变化）；foot_decor 无旧分配；旧 2 条 accessories thighhighs 被级联删除，75→73 行，其中 50 active/23 expired（升级前 62 active/13 expired）。真实副本上 closeup 人工写 foot+chest 两行、foot_decor 人工写 black_stockings+high_heels 两行持久化成功。
- **核心测试**：Release 13 组全过；更新默认/迁移类型数 12；`multiExpect` 包含 closeup(9)、foot_decor(17)、accessories(17)、outfit 等；断言 foot_decor 17 键及中文名、accessories 无旧 6 键、closeup 多选+description；v1→v4、v2→v4、pristine v3→v4 自动升级（v3→v4 旧 content manual 有效、旧 closeup/accessories 过期、closeup 人工 foot+chest 两行、foot_decor 人工黑丝+高跟鞋两行）。
- **全新 WPF + 真实 DSH**：builtin-v4 12 类型；右侧 12 行=10 多选 Checkbox+2 单选；sidebar 12 组；closeup 初始无，人工足部+胸部两个高亮/manual、切换足部取消后胸部保留；foot_decor 初始无，人工黑丝+高跟鞋两个高亮/manual 并 SQLite 两条；筛选 closeup=foot→仅a、foot_decor=black_stockings或white_stockings→仅a、Clear→2；编辑器 12 类、closeup/foot_decor multi true、BuildTypes 保留；真实 DSH 处理 b.jpg，job 12 类型 10 multi true/2 false、foot_decor description 正确；返回全部 12 类 AI：closeup=无、foot_decor=无，场景元素=户外/天空/日落黄昏/水面海/城市街景 5 值、道具=车辆、其余同上一版；已应用1失败0；各多选 DB 行数=UI 选中数；a 的 closeup 足部+胸部、foot_decor 黑丝+高跟鞋 manual 在 b 的 DSH 更新后保持。
- **边界**：本轮未新增其他类型/值；closeup 的 `no_closeup` 与原身体部位互斥、foot_decor 的 `barefoot` 与袜/鞋互斥目前由 AI description/人工判断约束（系统只强制 isNone 与正选互斥）；如需 UI/AI 强校验可另加 exclusive 语义。accessories 原六值被移除后相关旧标签按规则级联/过期，需要时可重标。

## 3. 真实桌面 UI / 截图

- 在更早的 v1 验收中曾用桌面自动化实际交互（启动、UIA 按钮/单选、读无障碍树、截图）；本轮的布局、排序、列表、灯箱、预览与元数据交互仍由同一套 XAML/ViewModel 承载，未做变更。
- 本轮新增 `StorageSettingsWindow` 与恢复/迁移遮罩，使用 Release 构建通过应用内 `--capture-ui` 真实创建窗口、绑定 VM 并渲染可视树验证；`--self-test` 验证真实主窗口加载、首屏/后台校对与预览状态。
- `--capture-ui` 从 Release 真实可视树渲染 8 张截图；PNG 经 alpha bbox 去掉非客户区透明边；另阶段 14/15 用 `RenderTargetBitmap` 保存 2 张（结构化双语编辑窗口、English 标签显示主窗口），共 10 张：
  - 图库主界面/手机照片元数据（1525×923）
  - 默认网格（1525×923）
  - 列表视图（1525×923）
  - 大图预览（1525×923）
  - 首次运行引导（1525×923）
  - 存储、启动与 AI 设置（685×803，实际窗口 700×840）
  - 单文件来源：只选目录中一张图（阶段 8 新增）（1525×923）
  - 标签：内容=照片（人工 · Override）与人物特写=足部（AI）（1525×923）
  - 自定义标签库结构化双语编辑器（阶段 14 新增，阶段 15 加宽重截）（1160×880；类型/值三列英文 key、中文名、English name，画质/Quality、高清/HD、普通/Normal，AI 说明、无单选、上移/下移/删除）
  - English 标签显示（阶段 15 新增，重新截取 09 为 1160×880 双语输入版）（1540×960；顶栏 Tag labels 中文/EN，左侧 Tag filters / Content / Close-up / Quality / All，右侧 Content=Expired · Pending update 与英文选项）
- 设置窗口截图确认：显示隔离数据位置与数据区短码/修订号，三个启动模式（后台增量校对/仅手动 F5/启动后立即校对）单选正常，索引 30 张、缓存摘要 28 张/485 KB，变更位置/恢复上一位置（隔离会话禁用）/打开目录/清理缩略图按钮及底部“完成”；阶段 13 重拍的“标签与 AI”卡片显示 **默认未勾选** 的“导入新图片时自动由 AI 判断标签（默认关）”、说明、新增 **“编辑标签库…”按钮**、`当前标签库：builtin-v1`、`DSH CLI：可用 · deepseek-account/deepseek-flash · 使用当前 DSH 登录` 与队列状态（窗口可滚动）。
- 主窗口截图确认：顶部排序区块右侧显示阶段 11 新增的“批量选择”按钮；左侧“标签筛选”两组（内容：全部/照片/动画/截图/无；人物特写：全部/无明显特写/足部/手部/胸部/无）显示正常且默认“全部”；右侧“标签”区显示两个类型及默认选中的“无”，徽标“未标注”；四来源计数（旅行 9、城市 5、手机相册 7、收藏 9）与 30 张网格/详情/缩略图正常。`08-tags-override.png`（阶段 10 新增，阶段 11 重新截取）：a.jpg 内容=照片 徽标“人工 · Override”，人物特写=足部 徽标“AI”，并显示新“批量选择”按钮与“AI 标签任务等待中…”（QA 数据中该图有 queued batch run），为人工 Override/AI 来源/队列状态的实际 UI 状态截图。

## 4. Release 发布包验收

打包命令（离线）：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/build-release.ps1 -NoRestore
```

- **阶段 19 交付说明（打包脚本保留 Data 实跑）**：用 `scripts/build-release.ps1 -NoRestore` 原地重建 `dist\MeowGallery`。脚本没有删除用户 `Data`；打包前后 Data 顶层文件 SHA-256 一致。本版 `builtin-v4` 按用户改动：closeup 改多选（9+none，旧身体部位值全保留，说明多选化），新增 foot_decor 足部装饰（17+none：棉袜/黑丝/白丝/其他颜色丝袜/过膝袜/吊袜带/足袋/裸足/高跟鞋/玛丽珍鞋/乐福鞋/运动鞋/靴子/凉鞋/拖鞋/木屐草履/其他鞋/无），accessories 移出原 6 个袜/鞋类值→17+none，其余 7 多选类型不变。原 v3 11 类型完整保留为 LegacyV3Definitions，pristine v1/v2/v3 都自动升 v4，自定义库不动。总表 12 类型 202 值。打包后已用真实新 exe 对实际 Data `--self-test` 升级：`user_version=9`、`integrity=ok`、`tag_library_version=builtin-v4`、revision 31、585 张图、1 来源、12 类型（content/rating multi_select=0，其余 10 多选=1）、202 值（foot_decor 18、closeup 10、accessories 18）、旧 75 分配中 2 条 thighhighs 级联删除后 73 行（50 active/23 expired；未受影响 active 50 保留，旧 closeup/accessories 过期）、定义指纹全非空、`foreign_key_check` 空；旧数据未丢失。发布 zip 及 SHA-256 见 `dist/SHA256SUMS.txt`。
- 发布目录 `dist\MeowGallery`（Release，核心库仍名 `PicViewer.Core`）现为带标签系统 + 内置 DSH CLI 自动标签 + 通用批量操作的版本，并保留用户的 `Data`（非演示状态，不打入 zip）；包含 `MeowGallery.exe`、`MeowGallery.dll`、`PicViewer.Core.dll`、`MeowGallery.deps.json`、`MeowGallery.runtimeconfig.json`、`portable.flag`、`SampleGallery/`、`docs/`、`scripts/`、`README.md`。
- zip `dist/MeowGallery-1.0.0-win-x64.zip` 根为 `MeowGallery/`；解压到空临时目录后确认无 `Data`、示例图库/docs/README/portable.flag 均在。
- **解压后的真实 `MeowGallery.exe`**（.NET `ProcessStartInfo`，`UseShellExecute=false`，`--add-folder <解压>/MeowGallery/SampleGallery --self-test <报告>`）退出码 0，运行约数秒自动退出且无 error.log/startup-error.log。自检报告：

```text
app = MeowGallery
windowTitle = 喵喵图库 · Meow Gallery
windowVisible = true
photoCount = 30 ; sourceCount = 1 ; hasSelection = true
previewLoaded = true ; previewLoading = false ; previewError = false
scanning = false ; backgroundCheckPending = false
storageReady = true ; startupCheckMode = Background ; storeRevision = 修订 2
indexSummary = 已索引 30 张照片
dataLocation = <解压>/MeowGallery/Data
```

- 便携模式自动创建 `Data/` 并写入 `library.sqlite`、`library.prev.sqlite`、`store.json`、`settings.json`、`store.lock`、`thumbnails/`，无异常日志。解压副本只用于验收，新 zip 本体不含 `Data`。
- 阶段 19 最终 zip 解压到隔离空目录后，用真实 `MeowGallery.exe --add-folder <解压>/MeowGallery/SampleGallery --self-test` 验证：退出码 0，`photoCount=30`、`sourceCount=1`、`previewLoaded=true`、`storageReady=true`、`scanning=false`、`backgroundCheckPending=false`、无 error.log/startup-error.log。随后同一发布 exe 用 `--export-tag-job` 对隔离便携 Data 导出任务：`typeCount=12`、202 值、30 张图、`libraryVersion=builtin-v4`；10 个类型 `multiSelect=true`（closeup/foot_decor/outfit/accessories/character_features/pose_action/props/scene/theme/adult_elements），content/rating 为 false；foot_decor 18 值；instructions 含 multiSelect 规则；新建便携库 `user_version=9`、12 tag_types（multi_select=1 为10）、分配表主键三列；默认偏好 false 时 outbox 不产生任务。
- zip 内含新版 README（13 张截图，新增 13-builtin-v4-closeup-foot-decor.png 展示人物特写多选足部+胸部与足部装饰多选黑丝+高跟鞋；保留 12-builtin-v3-tags.png、11-multi-select-tags.png 等历史截图）、13 组 Release 测试原始输出（`13 passed`）、[builtinv4-qa-results.txt](builtinv4-qa-results.txt)（90 行 PASS：真实 populated v3 rev30→v4 rev31/12类型/75→73行/50 active保留、WPF closeup及foot_decor多选/筛选/编辑器、真实 DSH 12 类 AI 输出）、[builtinv3-qa-results.txt](builtinv3-qa-results.txt)（72 行，builtin-v3）、[multitag-qa-results.txt](multitag-qa-results.txt)（80 行，阶段17通用多选）、[taxonomy-qa-results.txt](taxonomy-qa-results.txt)（40 行，builtin-v2 阶段16）、[bilingual-qa-results.txt](bilingual-qa-results.txt)（45 行）、[tag-expiry-qa-results.txt](tag-expiry-qa-results.txt)（45 行）、[custom-qa-results.txt](custom-qa-results.txt)（36 行）、[ai-qa-results.txt](ai-qa-results.txt)（48 行）、[dsh-qa-results.txt](dsh-qa-results.txt)（19 行）、[dsh-fix-qa-results.txt](dsh-fix-qa-results.txt)（14 行）、[tag-qa-results.txt](tag-qa-results.txt)、[delete-qa-results.txt](delete-qa-results.txt)、[标签系统设计](design/tag-system.md)、[AI 自动标签与通用批量设计](design/ai-integration.md)、[DSH CLI 内置 AI 标签处理器](design/dsh-cli-integration.md)、以及 `scripts/build-release.ps1`。

## 5. 性能基准（Release，2026-12-18）

命令：`dotnet run --project tests/PicViewer.Core.Tests/PicViewer.Core.Tests.csproj -c Release -- --bench --output docs/benchmark-results.md`。原始结果见 [benchmark-results.md](benchmark-results.md)。摘要：

- 100,000 条记录排序（3 次中位数）：修改日期新→旧 18.5 ms、旧→新 16.9 ms；名称自然排序 316.4 ms。
- 100,000 条 SQLite：checkpoint 后 33.74 MB；首次完整写入 2519 ms；打开+载入解析（3 次中位数）260.3 ms；delta 改 1+新增 1+删除 1 含事务与上一版备份 120 ms；无内容变化心跳平均 2.62 ms/次；Online Backup 到独立文件 106 ms（33.74 MB）。
- 30 张真实示例图片（28 张含 EXIF JPEG + 2 张 RGB PNG）：首次扫描+建 SQLite 76 ms（新读 30、失败 0）；再次启动只载入 SQLite 2.1 ms（元数据读取 0）；未变化重扫 4 ms（复用 30、新读 0，不写备份/不增修订号）。
- 30 张缩略图（最大边 480、并行度 6）：首次生成 164 ms（平均 5.5 ms/张，生成 30、失败 0）；全新服务实例 v4 键磁盘命中 4 ms（平均 0.1 ms/张，生成 0、磁盘命中 30）；缓存约 507.5 KB。
- SQLite 首次建库与 100k 载入高于 v1 二进制是已向用户说明并接受的取舍（为标签/搜索与事务可靠性）；基准使用本机 OS 文件缓存可能已热的环境，不是跨机保证。

## 6. 尚未覆盖 / 已知限制

- 清除人工 Override 的 UI、全文搜索 UI、FTS 触发器尚未实现；自定义标签库现为**结构化双语表单编辑 + JSON 导入导出**（key 必须为 ASCII 英文；中文显示名必填；English name 可选/留空回退 key；没有颜色字段、多值标签、按值单独说明）。*UI 的中英文切换目前作用于标签相关显示*：左右标签面板的类型/值名、筛选值、All、来源徽标/提示、标签区标题与该开关文案；**应用其它文案（顶部排序/批量按钮、设置窗口、Toast、文件信息等）仍为中文**，不是整个软件的完整本地化。过期机制按内容指纹做精确增量：删除 key/类型会立即级联，名称（中英文）/说明/“无”标记修改在下一次该图 AI 更新时清除；不做后台全量过期清理/按更新时间自动重标。内置 DSH CLI worker 依赖本机 DSH Desktop 安装/当前 DSH 登录及支持 image input 的模型（默认 `deepseek-account/deepseek-flash`）；运行用应用私有 `ai-bridge\dsh-cli\home`（从用户 `.dsh` 只读同步 `.credentials.yaml`），不再需要用户 `.dsh\profiles` 可写；`.dsh\.credentials.yaml` 需要可读。DSH 升级可能改变 CLI/patch 行，当前按 0.3.0-rc.4 验证；真实 DSH 运行只测了 demo 图的默认库和 `画质/Quality` 自定义类型（Content=Animation、Close-up=None、Quality=HD），并验证了改编/英文显示名过期→下一次真实 DSH 更新清除重标；没有做大规模标签准确率/大批量并发/超时/账号限流压测。**API Key provider（非 DeepSeek 模型）尚未实现**：仅有 `AiTaggingEngine` 与 `IAiTaggingWorker` 插口；无 API Key 管理/安全存储/HTTP 客户端，当前没有内置模型下载。`ai-bridge` 的交换协议见 [ai-integration.md](design/ai-integration.md)、[dsh-cli-integration.md](design/dsh-cli-integration.md)。严格内容哈希界面、`FileKey` 同卷改名匹配、孤立缩略图自动 GC、界面内取消迁移、按 SourceId 持久化选中来源均未实现。
- 同一数据区第二实例会被拒绝（已测），未提供只读并行模式；未做磁盘写满、掉盘中中断、断电/崩溃注入矩阵、网络驱动器或休眠恢复的实测；迁移失败/回滚逻辑以正常异常路径与单元测试为主。
- 未在真实 iPhone/Android 数万张混合 HEIC/DNG/高像素图库上做全量性能或兼容性矩阵；HEIC/AVIF/部分 WebP 解码依赖已安装的 Windows WIC 扩展。
- 大图预览仅适应窗口，不含缩放/平移；非标准/私有 EXIF MakerNote 仅原样保留，不在界面解析；Windows Property System 缺少的字段显示“未记录”。
- 键盘快捷键处理代码本轮未逐键做桌面自动化（原有 v1 验收基础仍在，核心排序/选择/灯箱路径由同一 UI 承载）；新存储窗口的按钮通过真实渲染验证，但未用 UIA 点击它完成迁移（迁移流程改由 AppViewModel QA 实际执行验证）。

## 阶段 20：开放式研究标签验收（2026-12-21）

- **规范驱动**：`openspec/changes/add-open-research-tags/` 先写 proposal/design/tasks 与 tag-system/builtin-taxonomy/ai-tagging/storage-recovery delta；完成后归档到 `openspec/changes/archive/2026-12-21-add-open-research-tags/`，并把行为合并到 `openspec/specs/`。迭代名称移入 `docs/development.md`，README 不再有迭代列表，也无截图。
- **实现**：schema v10（`tag_types.is_open`、`image_open_tags`），内置 `builtin-v5`（17 类型/207 值，含 ip/character/coser/source_platform/source_url 五个开放多选类型）；自由文本 1–1000 字符、控制字符拒绝、每图每类型最多 16 值、source_url 仅绝对 http(s) URL；手工添加/切换/none、AI/人工徽标、Override 冻结、按类型级定义哈希过期、动态筛选、可点击链接和编辑器 IsOpen。
- **自动化**：`docs/test-results.txt` 为 15 组 Release 核心测试（15 passed, 0 failed）原始输出；新增 `TestOpenEndedTags` 与 `TestOpenTagMigrationAndV4Upgrade` 覆盖上述语义，并验证 schema9→10 + v4→v5 的迁移保留封闭标签、无开放假数据。
- **真实副本迁移**：用隔离的真实库副本（原 rev196，585 图，9480 分配，schema9/builtin-v4）执行新 CLI `--export-tag-job`：得到 schema10/builtin-v5/rev197，17 类型 207 值，9480 条封闭分配保持有效、0 条开放假数据、integrity ok；详见 [open-tags-qa-results.txt](open-tags-qa-results.txt)。
- **真实 DSH 研究**：增强 prompt 后，DSH 会话工具序列为 `read_image` + 3 次 `web_search`，并将 coser 正值等开放标签成功应用到隔离副本；证据不足的 source_url/source_platform/ip/character 按规范保持 none，没有编造链接。DSH 请求工具列表包含只读 `web_search`、`web_fetch`。
- **WPF**：真实 `MeowGallery.exe --data-dir <隔离副本> --capture-ui` 退出码 0，截图显示开放类型 chips、AI/人工徽标、行内添加文本框和侧栏动态开放值筛选；截图仅本地 QA，不入库。
- **范围**：本轮只迁移了实际 `dist/MeowGallery/Data` 到 schema10/builtin-v5，尚未对实际 585 张图批量启动开放研究；真实 DSH 试验均在隔离副本上。后续批量运行需考虑联网检索耗时与准确率波动。

## 阶段 21：DeepSeek API 直接研究 worker 验证（2026-12-21）

- **规范**：先建 `openspec/changes/add-deepseek-research-worker/` proposal/design/tasks + ai-tagging delta；实现、验证、归档后合并到 `openspec/specs/ai-tagging/spec.md` 与 `docs/development.md` 迭代 21。
- **请求已验证**：真实 DeepSeek API 返回 200，`finish_reason=stop`，耗时约 88s，usage 报告 `tool_image_search=5, tool_search=28, tool_fetch=1`；请求使用实际图片（本地编码 JPEG，最长边≤1600）、deepseek-flash、thinking enabled、reasoning high、工具 deepseek_web_search + deepseek_read_url。之前 DSH 旧式 web_search 全 none 的机甲图得到 IP `DARLING in the FRANXX` / `DITF` / `ダリフラ` / `国家队`、角色 `鹤望兰号 / Strelizia`。
- **实际库**：用同一 worker 对实际库该图重打标（新 run applied，applied 23 行，unknown 0），previous all-none IP/character rows atomically replaced，open rows now 8 for target；rev 200，schema10/builtin-v5，integrity ok。source_platform=Pixiv(0.55) 低置信候选，source_url/coser 仍 none。原图未改。
- **设置/安全**：`AiTaggingEngine=deepseek-api`，API key 只在本机 `Data/settings.json`（已 gitignore），环境变量 `DEEPSEEK_API_KEY` 可作 fallback；文档/日志/仓库不含 key。UI 设置页新增 worker 选择、PasswordBox、保存并重启 worker；新引擎按1图/run，旧 DSH CLI 保留可切回。
- **测试**：`docs/test-results.txt` 为 16 组 Release 核心测试原始输出（16 passed, 0 failed），新增 `TestDeepSeekApiWorker` mock 验证请求体/字段/图片 data URL/回写/manual Override/缺 key/401/非 stop 截断失败；完整 QA 见 [deepseek-research-worker-qa-results.txt](deepseek-research-worker-qa-results.txt)。
- **风险**：真实 API 首次沙箱内遇到系统 Schannel 凭据失败，属执行环境非代码；以批准后的 HTTPS 复测成功。模型识别仍有不确定性（source_platform 低置信、source_url 保守 none）；未保证全库准确率。

## 阶段 22：外部打开动作修复验证（2026-12-22）

- **现象/根因**：打开链接无反应、文件夹显示 explorer 0xc0000142、原图拒绝访问；查询 token 完整性：运行中 MeowGallery=Low (S-1-16-4096)，全权限 shell=Medium (S-1-16-8192)。低完整性沙盒阻止 ShellExecute/Explorer，不能从进程内自行提权。
- **实现**：`ExternalActions` 检测低完整性并返回可操作提示；正常 Medium 下使用绝对系统路径 explorer/rundll32 兜底，统一处理 URL/原图/定位文件/打开数据目录；启动 toast + 点击时 MessageBox 告知正确重启方式。
- **验证**：WPF Release build 0 errors；核心 Release 16 组全过；检查旧运行进程 Low、正常桌面进程 Medium；重新打包并以 Medium Integrity 重新启动 MeowGallery，供真实点击复测。详见 [external-actions-qa-results.txt](external-actions-qa-results.txt)。

## 阶段 23：发布包 Medium Integrity 复核（2026-12-22）

- **问题修正**：第一次"从 Explorer 启动"建议不充分。复查显示 Explorer=Medium (0x2000)，但 Explorer 打开的 MeowGallery 仍 Low (0x1000)，因为工作区继承 `Low Mandatory Label` 到 `dist`/exe/zip；Windows 按可执行文件标签降低进程完整性。
- **修复验证**：icacls 递归改 `dist\MeowGallery` 与 zip 为 Medium；ShellExecute 启动的新 MeowGallery PID22836 token integrity=RID 0x2000 (Medium)、窗口可见。`scripts/build-release.ps1` 已内置自动 Medium 标签步骤和失败警告。文档 [external-actions-qa-results.txt](external-actions-qa-results.txt) 更新；代码逻辑不变（低完整性 guard 保留）。
