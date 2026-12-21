# AI 自动标签接入与通用批量操作（设计 + 实现记录）

> 状态：**已实现**（2026-12-18，schema v5）。本文记录“导入时自动 AI 标签”、“单选/批量更新 AI 标签、通用批量选择”的产品行为、队列协议与数据模型；文末 A1–A6 均已按推荐方案采用。
> 前置实现见 [标签系统](tag-system.md)（schema v4、人工 Override、标签筛选与离线 JSON 接口）。
> **阶段 12 更新**：用户随后选择 C 方案，应用已内置 [DSH CLI 标签处理器](dsh-cli-integration.md)：它会自动消费本文件的 outbox 并写回 inbox（复用当前 DSH 登录模型，每 run ≤4 图）；原先的“文件任务箱/外部 worker”协议仍保留并兼容。
> **阶段 13 更新**：标签库可在设置窗口“编辑标签库…”中自定义（JSON 编辑/导入导出/恢复内置）；schema v6 增加 `tag_types.description`，自定义 `types[].description` 随任务进入 DSH 提示词；队列/Outbox 结构本身未变。详见 [tag-system.md](tag-system.md) §2.1。
> **阶段 14 更新**：自定义标签库改为结构化编辑器（保留 JSON 导入导出）；schema v7 增加 `image_tag_assignments.definition_hash`。修改类型名/说明、值名或“无”标记会让旧分配过期；过期标签不再算有效 Override、不进入任务 `existingTags`，在下次该图 AI 结果写回前清除并重新标注。详见 [tag-system.md](tag-system.md) §2.1。

## 1. 目标与非目标

### 目标

1. 增加偏好开关 **“导入新图片时自动由 AI 判断标签”**，默认**关**。开启后，新进入图库的图片自动生成 AI 任务，结果回来时写回 SQLite；人工 `manual` Override 永远不被修改。
2. 可对**单张**或**指定多张**图片发起“更新 AI 标签”。批量更新只覆盖 AI 可改的类型（未标注/旧 AI 值）；任何人工 Override（包括人工选的“无”）都不动。
3. 批量选择做成**通用能力**，不绑定在“批量 AI 标签”按钮上；当前可接入两个动作：批量更新 AI 标签、批量从图库删除。之后可继续加入批量导出、批量标记等动作。
4. 自动/批量请求都是**异步、可恢复、可观测**的：不阻塞导入、扫描、预览；等待 AI 时明确显示队列状态；结果无效不会污染数据。

### 非目标（本轮不做）

- 不内置/下载视觉模型，不在应用进程里调用大模型。沿用“外部 AI worker”思路，通过任务文件交换（见 §3）。
- 不改写原图、EXIF 或任何原图片段；AI 结果只写图库 SQLite。
- 不做“开启开关就全库补打标签”；开启只影响之后首次进入图库的新图片。已有图片用单选/批量更新。
- 不做标签库配置界面（仍是 `builtin-v1` 种子，见标签系统文档）。
- 不做并发多个标签订阅 provider、云端账号/密钥管理 UI、自动定期重跑 AI。

## 2. 偏好开关与导入触发

### 2.1 偏好项

- `AppSettings.AutoTagOnImport`（bool），默认 **false**；存 ConfigRoot 的 `settings.json`。旧 settings 没有该字段时 bool 默认 false；切换数据区不改变偏好。
- UI 放在设置窗口新增的“标签与 AI”分区（现有“存储与启动设置”窗口扩展或更名“设置”）：
  - 标题：**导入新图片时自动由 AI 判断标签**
  - 开关/复选：默认关；helper：“仅对首次进入图库的图片生成 AI 任务；已有标签的图片不会自动重跑。人工 Override 不会被覆盖。”
  - 旁注队列状态：`AI 任务等待 N · 已应用 M · 失败 K`（如果暂时没有队列可省略/显示就绪）。
- 当前不做 provider 配置 UI：使用固定的本地文件桥接目录（§3）；未来可在此加 provider 选择/测试连接。

### 2.2 何时触发自动任务

- 触发条件：**一次扫描成功保存后，出现首次进入图库的新 `ImageId`**，且 `AutoTagOnImport == true`。
  - `AddFoldersAsync` / `AddImageFilesAsync` / `AddPathsAsync`（含拖入）首次添加的新图片 → 触发。
  - F5、后台校对、来源重挂后的扫描如果新发现了文件 → 那些新 `ImageId` 触发。
  - 仅是读缓存启动、未变化重扫、修改已有文件（同一 ImageId）→ 不触发“自动重跑”；已有 AI 标签更新走显式单选/批量。
  - 来源重新定位/re-home 沿用旧 ImageId → 不当作新图片。
  - 删除后重新加入的图片是新 ImageId（单文件重加、移除来源后重加等）→ 属于“新图片”，会触发。
- 触发点放在 `LibraryService` 扫描结果的增量信息里：新增 `AddedImageIds`（或一个 `ScanDelta`，含新增/移除/更新 ImageId 列表）。UI/队列服务只消费**成功落盘的扫描结果**，不会把失败/取消扫描的新图片误提交。
- 在一次扫描完成后同步（await，很快）把新增 ID 加入 AI 队列（见 §3），不让“应用关闭导致还没提交”丢任务；同一扫描的全部新图片合并为**一个 run**（例如一次导入 100 张 → 一个 100 图片任务）。`AddPathsAsync` 同时带文件夹与单文件时若连续触发两次扫描，各自的新增 ID 分别入队（同一图片不会重复/被覆盖；后续可再做跨扫描合并）。
- 开关**关闭 → 打开**：不回溯全库；只影响之后进入图库的图片。已有的未标注/旧 AI 图片由单选/批量更新。若希望首次开启后可一键“全库筛选后批量更新”，直接使用批量选择（§4）即可。
- 开关**打开 → 关闭**：停止为后续新图片创建 auto-import 任务；**取消尚未被 AI worker 取走的 auto-import 任务**（状态 `cancelled/superseded`，从 outbox 移走）；不取消用户手动发起的 single/batch run。已经被 AI 取走并返回的结果可以继续应用（我们无法可靠撤回外部 worker 的工作）——或者若用户希望“一律丢弃”，收到结果时先看开关并标记 `cancelled` 不写回；**推荐丢弃尚未应用的旧 auto-import 结果**（仍只影响自动任务，不影响手动 run）。
- 发任务前跳过完全被人工覆盖的图片：如果该图片所有类型都已有 manual 值，没有 AI 可改的字段，则不把它放进自动 run（避免无意义任务）；部分类型人工仍可发给 AI 填其他类型，apply 时会按 override 跳过人工类型。

## 3. AI 接入结果方案：持久任务箱 + 文件桥接

### 3.1 已有基础与推荐形态

已有离线接口：`TaggingJobCodec.CreateJob` 生成标签库+图片的任务 JSON；`--apply-tags` 校验后调用 `ApplyAiTagSuggestionsAsync`，已实现 manual 跳过、AI 替换旧 AI、未知值拒绝、SQLite 写回。现在缺的是“自动/批量任务被谁在何时调用、结果如何可靠回来”。

推荐**默认 File Bridge（文件任务箱）**，不引入应用内模型或网络监听：

```text
StoreRoot\
  ai-bridge\
    outbox\       <runId>.json             应用写好的任务（等待 AI worker）
    inbox\        <runId>.json             AI worker 写回的结果（等待应用校验/写回）
    processed\    <runId>\job.json + result.json  成功应用后归档
    failed\       <runId>\job.json + result.json + error.txt  校验/应用失败归档
    superseded\   ...                      被新任务取代/取消耗时的归档（可不保留任务大文件）
```

任务箱放在 **StoreRoot** 内，这样切换数据位置/复制数据区时任务文件和图片身份一起迁移（`StoreRelocationService` 需把 `ai-bridge` 一并复制；默认空目录不放入发布 zip）。`StoreRoot` 的 `store.lock` 仍限制同一 Store 同时只有一个应用实例；外部 worker 不使用这个锁，它只读写 outbox/inbox 文件。

`IAiTaggingProvider` / 队列服务作为内部接口：`Dispatch(run)` 写 outbox；`PollResults()` 扫描 inbox；默认唯一实现是上述文件桥。以后可以加“自动运行本地 worker 命令”或 HTTP provider，不改 UI/批量逻辑。

### 3.2 任务 JSON 扩展（向后兼容现有 `--export-tag-job`）

在现有 `TaggingJobDocument` 增加可选字段：

```json
{
  "schemaVersion": 1,
  "kind": "MeowGallery.TagJob",
  "runId": "9f6f…",
  "reason": "auto-import",             // auto-import | single-update | batch-update | cli-export
  "generatedAt": "…",
  "libraryVersion": "builtin-v1",
  "types": [ /* 完整标签库配置，每类型含 isNone */ ],
  "images": [ /* 仅本次 run 的图片：imageId/path/尺寸/现有 AI+manual 标签 */ ],
  "instructions": "…"
}
```

- `runId` 为每次任务的新 GUID（N 格式）；旧 `--export-tag-job` 文件可以不带该字段（离线手动导入仍可用）。`reason` 便于审计和自动任务取消策略。
- AI worker 读取 `outbox\<runId>.json`（图片用 `images[].path` 只读查看；标签库用 `types`）；写结果时**必须回传 `runId`**（新增到 `TaggingResultDocument`）和 `libraryVersion`，否则应用拒绝。
- 结果仍为现有 `schemaVersion=1`, `libraryVersion`, `items[].imageId`, `tags[{type,value,confidence}]`。可只给部分图片/类型；没有给出的保持原状。未知 type/value、库版本不符、schema 不符整批拒绝。**结果中的 `runId` 必须匹配 outbox 文件对应 run**。
- 现有 `--export-tag-job`/`--apply-tags` 保留为**离线/显式手动**渠道（GUI 关闭时用）；它们不经过自动队列，仍直接 `ApplyAiTagSuggestionsAsync`（manual 规则相同）。在 GUI 里导入外部结果文件不在本次范围。

### 3.3 AI worker 契约（外部脚本/我/其它服务）

1. 轮询/监听 `StoreRoot\ai-bridge\outbox\*.json`（或用户把任务文件转交给 AI）。
2. 只读打开 `images[].path` 的图片（绝不修改原图），按 `types` 中每个类型和 `values` 判断；优先给每个类型一个值并附 0..1 `confidence`；无法判断的类型可省略（保持原状）。
3. 结果先写临时文件再原子 rename 到 `inbox\<runId>.json`；不要直接编辑 outbox 文件。
4. worker 不需要了解 Override 的存储细节；即使给出与 manual 冲突的值，应用按 `manual` 跳过并报告 `skippedManual`。worker 不应尝试“猜测”或修改人工标签。
5. 若任务 `reason` 被取消/取代，outbox 文件会被移到 `superseded`；worker 见到后直接忽略，结果被应用按状态丢弃。

### 3.4 应用侧队列、轮询与幂等

在 SQLite schema v5 增加队列台账（也可先用文件状态；推荐台账，才能重启恢复/去重/显示状态）：

```sql
ai_tag_runs(
  run_id TEXT PRIMARY KEY,
  reason TEXT NOT NULL,                 -- auto-import | single-update | batch-update
  status TEXT NOT NULL,                 -- queued | applied | failed | superseded | cancelled
  created_utc_ticks INTEGER NOT NULL,
  completed_utc_ticks INTEGER,
  image_count INTEGER NOT NULL,
  applied_count INTEGER NOT NULL DEFAULT 0,
  skipped_manual_count INTEGER NOT NULL DEFAULT 0,
  unknown_count INTEGER NOT NULL DEFAULT 0,
  error TEXT
);
ai_tag_run_images(run_id TEXT NOT NULL, image_id TEXT NOT NULL, PRIMARY KEY(run_id,image_id));
```

- `LibraryService`/新的 `AiTagQueueService` 在持 `_scanGate` 时入队：创建 `queued` run + 关联图片 ID，写 outbox 文件（临时+rename）。入队不读取原图、不解码缩略图，耗时很小；完成后扫描仍可继续。
- **去重/取代**：同一图片若已有另一个 `queued` run（无论 auto/single/batch），新 run 入队时把旧 run 标 `superseded` 并把旧 outbox 文件移到 `superseded`；一个图片同一时刻只属于一个 queued run。旧 run 的结果若已经在 inbox，看到 run 状态不是 `queued` 就移到 `superseded` 不写回。这样旧 AI 结果不会覆盖后来的新请求。若旧结果已应用，新 run 之后应用会按 AI 覆盖旧 AI（manual 仍跳过），符合“更新 AI 标签”。
- **轮询**：GUI 运行期间用轻量 `DispatcherTimer`（约 1.5–2 s；窗口重新激活也检查一次）查看 `inbox`；启动时先恢复 `queued` run（outbox 中仍存在则等待；若 outbox 丢失则失败/重建说明）并处理已有 inbox。无 queued run 时可不扫目录（状态里记录 pending 列表）；不后台紧循环。
- **原子应用**：检测 `inbox/<runId>.json` → 校验 JSON/runId/libraryVersion/type/value → 解析 `TagSuggestion` → 在**同一个 SQLite 事务**中：对非 manual 类型 upsert AI 分配、更新 revision/备份、将 run 标 `applied` 并写计数/完成时间 → commit 成功 → 移动 job/result 文件到 `processed/<runId>/`。若应用失败（invalid 或 SQLite 错误）：事务不写标签，run 标 `failed` + error，文件移到 `failed/<runId>/`，不自动重试，UI 显示失败；用户可重新发起 run。若崩溃发生在 commit 后移动文件前，启动/下次轮询见台账 `applied` 就把文件归档，不重复写。
- **人工 Override 并行修改**：run 等待 AI 时用户手动点了某类型 → 该类型写 `manual`；结果回来时 `ApplyAi` 的既有规则跳过它并计入 `skipped_manual`，其他类型可应用。人工标签的 assignment、时间与来源完全不动。
- **图片被删除/来源移除**：run 中缺失的 imageId 跳过计入 `unknown`，其余仍应用；删除图片时级联掉分配，run 台账历史保留（不设置指向 images 的外键）。`ai_tag_run_images` 只是关联记录。
- **关闭/切换数据区/重开**：queued run 与 outbox 文件持久保留；重开应用继续轮询；切换 Store 时旧 UI 队列上下文切换为新 Store 的队列（`AiTagQueueService` 重新绑定 StoreRoot），旧 Store 队列文件保留；`StoreRelocationService` 复制 `ai-bridge` 并在新 Store 目录继续。

### 3.5 错误 / 状态反馈

- 队列状态（`ai_tag_runs` 最近统计 + 内存 pending）：
  - 状态栏/侧栏缓存卡片附近小字：`AI 标签：等待 3 · 已应用 12 · 失败 1`（`queued` 才计入等待；没有可隐藏或显示“就绪”）。右详情标签区在选中图片属于 queued run 时显示 `AI 排队中…`。
  - 自动应用成功 Toast：`AI 标签已更新 · 应用 X 张 · 跳过人工 Override Y 个类型`；失败 Toast/状态显示简短原因（可点击/查看 failed 目录 error 文件；本轮不做完整任务中心 UI）。
- 不因为 AI 失败阻塞导入/浏览/手动打标签/删除；失败 run 可重新发起。
- 所有 JSON 与错误文本均为本地；应用自身不联网。任务包含原图路径、尺寸、标签，属敏感派生数据；bridge 目录遵循 StoreRoot 的隐私/备份策略（文档说明）。

## 4. UI：单张更新 + 通用批量选择

### 4.1 单张

- 右键菜单新增一项：`更新 AI 标签…`（与现有 `从图库删除…` 并列；放在文件名/删除之前）。确认说明：“提交这张图片给 AI 更新非人工标签；人工 Override 不会变。继续？”确认后 `EnqueueAiRun([imageId], reason=single-update)`，不阻塞 UI；Toast `已提交 AI 标签任务（等待 AI）`。队列取代该图片旧的 pending run。
- 右侧照片详情“标签”顶部可加一个小链接 `更新 AI 标签`（可选，推荐；与右键动作等价），点击后同样入队；若该图片所有类型已人工 Override，提示“没有可由 AI 更新的类型”。
- 等 AI 期间仍可继续浏览/手动打分；人工选择立刻写 `manual`，结果回来不会改它。

### 4.2 通用批量选择

目标：选择集合不再和“当前预览的选中照片”绑定，批量动作与选择逻辑分离。

**进入方式**

- 顶部图片工具栏（排序/视图控件附近）新增按钮 **`批量选择`**（图标+文字或仅图标带 tooltip）。进入后：网格卡片/列表行出现复选框（不改变缩略图布局；hover 也可提示），底部出现批量操作条。
- 选择模式中单击卡片/列表行 = 切换该图选中（同时仍可以更新右侧预览，便于确认）；`Ctrl+A` 或操作条“全选当前”只选择当前筛选结果；`清除` / `Esc` 清空选择并退出模式；关闭/撤回模式清空。
- 普通模式保持现状（单击=预览选择、双击=灯箱、右键=单张菜单）。右键菜单在批量模式也可保留单张动作，但批量动作只作用于勾选集合，两者视觉区分。

**通用模型（建议）**

```text
PhotoBatchSelection（VM，通用）
  IsBatchMode : bool
  SelectedIds : HashSet<Guid>              （ImageId，不依赖行/路径/排序）
  SelectedCount / HasSelection
  Toggle(ImageRecord) / SelectAll(visibleIds) / Clear() / Exit()
  BatchActions : IReadOnlyList<BatchActionViewModel>

BatchActionViewModel（可插拔）
  Id, Title, Glyph, IsDestructive, RequiresConfirmation
  ConfirmTitle, ConfirmMessage(selectedCount)
  ExecuteAsync(context: selectedIds, progress, cancellationToken) -> BatchActionResult
```

- 操作条只遍历 `BatchActions` 渲染按钮；选择逻辑不认识“AI 标签”或“删除”。以后加“批量导出/批量加标签/批量移动”只需注册新 action。
- 选中集合规则：
  - 只按 `ImageId` 保存；切换排序、滚动、虚拟化、刷新同一个图库不会丢。
  - 切换来源/标签筛选、切换 Store/恢复位置、批量删除完成后清空选择并退出（避免对不可见集合误操作）；扫描完成后移除已不存在的 ID，其余保留。
  - “全选当前” = 当前 `_displayPhotos` 的 ImageId 集合（已套来源+标签筛选+排序）；显示 `已选 N 张`，`全选当前` 按钮可重复点击无副作用。 
- 首次实现注册的两个动作：
  1. **更新 AI 标签**：确认提示包含选定数；调用队列 `EnqueueAiRun(ids, reason=batch-update)`。排除“全部类型都 manual”的图片（若全被排除提示无 AI 可改）；部分 manual 的照常提交，结果只更新非人工类型。提交后清空选择/退出模式并 Toast `已提交 N 张图片给 AI`。这与单张/自动使用同一队列与人工跳过逻辑。
  2. **从图库删除**：确认 `仅从图库删除这 N 张图片，不删除原文件；来自文件夹来源的图片以后校对不会恢复，单文件来源会一并移除。继续？`。调用新的批量后端（见 §5）；完成 Toast `已从图库移除 N 张图片`；清空选择/退出。
- 其他动作可后续插入（如批量导出原图、批量打开、批量加标签）；无需改选择集合或工具栏。

### 4.3 单张/批量/自动共用一条写入路径

```text
自动导入新 ImageId ─┐
右键单张 更新AI标签 ─┼──► AiTagQueueService.Enqueue ── outbox/<runId>.json
批量选择 更新AI标签 ─┘                                         │
                                                        外部 AI worker
                                                               ▼
                 ApplyAiTagSuggestionsAsync ◄── inbox/<runId>.json（校验/去重/manual 跳过）
                               │
                       同一 SQLite 事务写标签 + run 状态
```

因此“人工 Override 不动”只实现一次（已有 `ApplyAiTagSuggestionsAsync` 的 manual 规则），自动、单张、批量共用；不存在三套不同步的逻辑。

## 5. 批量删除后端建议

当前单张删除：`LibraryService.RemoveImageAsync(imageId)` 在一个事务中写排除记录 + 删图片 + 重扫/备份。批量删除不能循环调用 N 次（会 N 次 revision/备份/扫描）。

- 新增 `LibraryService.RemoveImagesAsync(IReadOnlyCollection<Guid> imageIds)`：
  - 在 `_scanGate` 内选出仍然存在的 ImageId；对集合中每个图片计算覆盖的 folder 来源 exclusions，同时收集要移除的 file 来源 ID；一次性调用 `RescanCoreAsync`（或内部带多 exclusions 的版本）。
  - 只做**一个** `ApplyScanChanges` 事务：排除记录 + 图片删除 + 来源更新，revision+1、上一修订备份一次。
  - 返回 `BatchRemoveSummary(Requested, Removed, Missing, SourcesRemoved)`；缺失/已移除的 ID 跳过计入 Missing。
  - 不删除原图；单文件来源同单张语义移除；排除记录/来源级联规则与现有单张完全一致（批量删除不会改变单张语义）。`RemoveImageAsync` 可作为此方法的一元素特例或继续共享私有实现。
- UI 批量删除调用此方法后刷新来源筛选/标签状态/投影/选中；批量 AI 标签只 enqueue，不直接写标签。

## 6. 持久化、迁移与兼容

- `AppSettings.AutoTagOnImport` 默认 false，存 `ConfigRoot\settings.json`；旧 settings 缺失字段默认 false；设置往返测试。
- SQLite `SchemaVersion = 5`：
  - 新表 `ai_tag_runs`、`ai_tag_run_images`（可含 run 状态/统计，不引用 images 外键以保留历史）；`v1/v2/v3/v4 → v5` 自动事务升级，保留所有来源/图片/排除/标签/StoreId。
  - 现有 `image_tag_assignments` 不变；`SaveTagAssignments` 继续推进 revision/backup。
- `StoreRoot\ai-bridge\` 为派生队列目录：`StoreRelocationService` 复制整个目录（outbox/inbox/processed/failed）；迁移后队列继续；清理缓存不删除它。旧 store 没有目录时新版本启动不自动建空任务；首次 enqueue 时创建。
- 现有 `--export-tag-job`/`--apply-tags` 继续可用；新增 JSON `runId` 可选字段对旧结果/旧任务向后兼容。GUI 的自动/单张/批量任务只走 bridge 队列，不走 `--apply-tags`（避免和 GUI 抢 StoreLock）。
- 如果未来要“内置调用模型/HTTP API”，只在 `IAiTaggingProvider` 下新增适配器；当前文件桥目录协议保持不变。

## 7. 验收计划（实现时）

1. **设置**：默认/缺失 settings 时 `AutoTagOnImport=false`；往返 true/false；切换 Store 保持；旧 settings 无字段不变。
2. **触发**：开关 true 时 AddFolders/AddFiles/Rescan 发现新 ImageId 才入队；未变化重扫/读缓存/文件修改同 ImageId 不入队；开关 false 完全不入队；开启前已有图片不自动补。一次导入多张→一个 run；自动 run 跳过全 manual 图片。关闭开关取消未取走的 auto-import run，但 single/batch 仍执行。
3. **队列/幂等**：入队写 outbox/台账 queued；重复轮询不重复应用；runId 不匹配/库版本不符/未知值/坏 JSON 标 failed 不改标签；同一图片新 run 取代旧 queued run，旧结果忽略；应用与 run 状态同事务，崩溃后重启不重复；删图、Relink、Store 切换后队列/结果处理符合设计。
4. **Override**：auto/single/batch 三条路径遇到 manual（含人工“无”）均跳过，人工值/时间戳/来源不变；非人工类型 AI 可更新；人工在等待期间设置会生效；manual 在 AI 后设置，再发新 run 仍被跳过。
5. **批量选择 UI**：进入/退出、复选框、点击切换、全选当前筛选、清除、Esc、排序保持、筛选/切换 Store 清空、删除后清理选择；`BatchActions` 可插拔（注册假 action 验证无需改选择模型）。
6. **批量动作**：批量 AI 标签只入队，selected 数量/原因/图片 ID 正确，全部 manual 被排除提示；批量删除一次 revision/备份、exclusions 完整、单文件来源移除、原图哈希/mtime 不变、missing 计数正确。
7. **UI QA**：真实 MainWindow 中开关默认关/可切换、右键单张“更新 AI 标签”、批量模式、操作条按钮、勾选/全选/清除、Toast/queue 状态。
8. **CLI 兼容**：既有导出/应用命令与测试继续通过；bridge 新 run 任务可被现有 worker 格式解析（新增 runId/reason 字段可忽略）；结果带 runId。

## 8. 已采用的取舍（A1–A6）

| # | 采用的方案 | 备选 / 影响 |
|---|---|---|
| A1 | **采用本地文件任务箱 bridge**（StoreRoot\ai-bridge outbox/inbox；外部 AI worker 处理）；暂不做应用内自动调用模型/HTTP | 若想应用自动启动本地模型命令或调用 HTTP 服务，需要再设计 provider 配置/凭据/重试；本轮范围更大 |
| A2 | AI 仅处理“首次进入图库的新 ImageId”；F5/后台扫描新发现的文件也算；修改已有文件不自动重跑 | 只对 AddFolders/AddFiles 按钮触发；或任何 rescan 变化都重跑（噪声/成本高） |
| A3 | 开关关闭时取消尚未应用的 auto-import 任务；手动 single/batch 不受影响 | 允许已排队自动任务继续完成；或仅阻止新任务（旧结果仍可能写回） |
| A4 | 批量选择采用**显式“批量选择”模式 + 复选框 + 底部通用动作条**；筛选/切 Store 时清空选择 | 常显复选框或 Ctrl/Shift 多选（更复杂、与预览选择交互冲突） |
| A5 | 批量 AI 只覆盖非 manual 类型，允许同一张图其他类型更新；全部 manual 的图跳过不提交 | 只要有一个 manual 就整张跳过（会让只 override 一个类型就无法自动更新其他类型） |
| A6 | 批量删除后端单事务一次完成（N 张一个 revision/备份），与单张删除同语义 | 循环单张删除（实现快但 N 次备份/扫描，不推荐） |

以上 A1–A6 已按推荐方案实现；自动化、WPF QA、文档、截图与发布包见 [verification.md](../verification.md)。
