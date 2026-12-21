# 标签系统：类型化标签库、人工 Override 与 AI 回写接口

> 状态：已实现（2026-12-18；阶段 13 自定义标签库；阶段 14 结构化编辑器与过期机制；阶段 15 双语显示；阶段 16 图库样本分析的 builtin-v2 分类；阶段 17 多选标签类型；阶段 18 builtin-v3 P0+P1 内置多选词表；阶段 19 builtin-v4 closeup 多选 + foot_decor 足部装饰）。标签表随 schema v4 引入；当前应用 SchemaVersion=9（v5 AI 任务台账，v6 `tag_types.description`，v7 `image_tag_assignments.definition_hash`，v8 `name_en` 双语显示名，v9 `tag_types.multi_select` 与分配表三列主键）。标签库使用结构化配置窗口（类型/值表单 + JSON 导入导出）。阶段 12 内置 DSH CLI worker 见 [dsh-cli-integration.md](dsh-cli-integration.md)。

## 1. 需求对应

1. **按类型分类的标签库**：`tag_types`（类型）+ `tag_values`（类型下的内容）；每个类型有且仅有一个 `is_none` 的“无”属性。
2. **标签在右侧图详情显示**：详情面板“标签”区按类型显示一排可选择值；没有显式赋值的类型默认显示该类型的“无”（来源标记“未标注”）。
3. **标签筛选**：侧栏“标签筛选”每个类型一组单选（全部 + 该类型所有值，包括“无”）；多类型条件按 AND 组合，可与来源筛选同时使用。未显式赋值的图片等价于该类型“无”，因此选“无”会包含没有人物/未标注的图片。
4. **AI 自动打标接口**：命令行导出 JSON 任务（图片路径 + 完整标签库配置 + 已有人工/AI 标签），外部 AI 填写结果 JSON 后用另一条命令校验并写回 SQLite。标签来源区分 `manual`（人工，Override）与 `ai`（自动）；人工选择的类型之后 AI 永远不会覆盖；AI 可以替换自己之前的 AI 值。写回的是图库的 SQLite 数据，**不改写原图或原图元数据**。

## 2. 默认内置标签库（builtin-v2）

默认种子定义集中在 `src/PicViewer.Core/Models/TagModels.cs` 的 `BuiltInTagLibrary.Definitions`；首次建库或从旧 schema 升级时写入 `tag_types`/`tag_values`，并记录 `meta.tag_library_version = builtin-v2`。未经修改的旧 `builtin-v1` 在 `LibraryService.InitializeAsync` 中自动升级到 v2（`LegacyV1Definitions` 仅用于识别 pristine v1；用户自定义过的库不覆盖）。用户可以在“存储、启动与 AI 设置 → 编辑标签库…”中自定义标签库（见 §2.1）。

| 类型 key | 类型名称 | 值（key=名称；无属性加粗） |
|---|---|---|
| `content` | 内容 / Content | `photo`=照片、`illustration`=插画、`anime_frame`=动画截图、`game_cg`=游戏CG、`comic`=漫画、`sketch`=线稿/草稿、`render_3d`=3D渲染、`ui_screenshot`=界面截图、`meme`=表情包/梗图、`text`=文字/文章、**`none`=无法判断** |
| `closeup` | 人物特写 / Close-up | `no_closeup`=无明显特写、`foot`=足部、`hand`=手部、`chest`=胸部、`legs`=腿部、`thighs`=大腿、`hips`=臀部、`armpits`=腋下、`navel`=肚脐、**`none`=无** |
| `rating` | 内容分级 / Rating | `general`=全年龄、`suggestive`=色图、`explicit`=黄图、**`none`=无法判断** |

“无”语义：例如图中没有人物时 `closeup=none`；“无明显特写”表示有人物但无明确身体部位特写。当前每个类型是**每张图片单选**；未显式赋值的类型在界面/筛选/导出中仍可通过 `none` 值表达。

### 2.1 自定义标签库配置（阶段 13；阶段 14 结构化界面 + 过期）

- **结构化界面**（阶段 14）：设置窗口“标签与 AI” → “编辑标签库…” 打开 `TagLibrarySettingsWindow`，左侧类型列表（添加/删除/上移/下移），右侧编辑选中类型的 `key`、显示名称、AI 判断说明（description），以及值的 `key`、显示名称、单选“无”、添加/删除/上移/下移。顶部/底部仍提供从 JSON 导入、导出 JSON、填入内置默认、保存并应用；JSON 作为备份/批量交换格式保留。
- **JSON 结构**（`TagLibraryCodec`，字段 camelCase，支持注释/尾逗号）：`{ "version": "...", "types": [ { "key", "name", "description", "values": [ { "key", "name", "isNone" } ] } ] }`。`version` 只是导出时显示当前版本；保存时由应用生成新版本（或恢复默认时 `builtin-v1`）。
- **校验**（`TagLibraryRules.Validate`）：类型至少 1 个；每个类型至少 2 个值且**恰好一个 `isNone=true`**；类型 key 全局唯一（忽略大小写）；值 key/名称在类型内唯一（忽略大小写）；类型/值名称非空；key 匹配 `^[A-Za-z][A-Za-z0-9_-]{0,63}$`；类型名/值名 ≤80 字符、description ≤4000 字符；上限 50 个类型/每类型 60 个值。编辑器添加类型/值自动生成合法且不重复的占位 key；删除“无”后自动把相邻剩余值设为“无”；校验失败不改库。
- **description**：类型级 AI 判断说明，随 `TaggingJobType.description` 进入 AI 任务；DSH CLI 提示词按 `job.types[]` 动态输出说明与允许值。内置两个类型在 v6 升级时补说明；自定义时应在 description 写清每个 value key 的含义，特别是 `isNone` 的“无”与“无明显特写”等区别。
- **定义指纹与过期（阶段 14；schema v7）**：`image_tag_assignments.definition_hash` 保存分配时的内容指纹。`TagLibraryRules.ComputeDefinitionHash(type,value)` 使用 `type.Key`、`Type.Name`、`Type.Description`、`value.Key`、`value.Name`、`value.IsNone` 的规范串 SHA-256（**不含**显示顺序、sibling values、numeric id、颜色）。`IsAssignmentExpired(currentLibrary, assignment)`：指纹与当前库对应 type/value 的计算值不同即过期；缺少 hash 的旧/直接存储测试行视为未过期（正式行 v7 迁移回填、所有人工/AI 写入都会带 hash）。
- **何时过期**：只改显示顺序、增加/移除其他不相关类型/值，不会让未改动的标签过期。**修改类型显示名称/说明、值显示名称、“无”标记**（key/id 保留）时旧分配留在 DB 作为 tombstone 但立即标记过期：右侧显示“过期 · 待更新”（有效选中值按该类型 `none` 处理），不参与筛选、不算有效人工 Override、不进入新 AI 任务的 `existingTags`，因此不会阻塞 AI 重判。**修改 key/删除类型/值**仍按现有行为立即更新或级联删除原分配（人工也丢）。
- **下次更新清理**：`LibraryService.ApplyAiTagSuggestionsAsync`（CLI/接口）与 `ApplyAiTagRunResultAsync`（DSH 队列写回）在解析新建议前，按目标图片调用 `RemoveExpiredAssignmentsForImages`：`SqliteCatalogStore.DeleteTagAssignments` 删除该图片所有过期行（含人工），`ResolveAiAssignments` 再按更新后的 `_tagAssignments` 执行人工跳过/AI 覆盖；`SetImageTagAsync` 的新人工选择、`ResolveAiAssignments` 的新 AI 建议都写入当前指纹。`TaggingJobCodec.CreateJob` 过滤过期 existingTags；`AiTagQueueService.EnqueueAsync` 计算 all-manual skip 时忽略过期 manual。`TaggingJobType.Description` 随 job 输出；`DshCliTagWorker.BuildPrompt` 按每个类型 `description` 动态生成 AI 判断说明与允许值。
- **分配保持（按 key）与预览**：`SqliteCatalogStore.ApplyTagLibrary` 在一个事务中按 key（忽略大小写）更新/插入类型和值并保留数值 ID；先清 `is_none` 再置每类型唯一 none；删除不在新库中的值/类型（级联分配）；写 `tag_library_version`/revision/saved_at 并备份 `library.prev.sqlite`。`PreviewChange` 返回 Added/RemovedTypes、Added/RemovedValues、RemovedAssignments、RemovedManualAssignments、**ExpiredAssignments、ExpiredManualAssignments**；窗口对破坏性/过期变更显示警告确认（列明立即移除与过期数量及人工数量）。
- **版本与旧任务**：有意义变化时 `LibraryService.ApplyTagLibraryAsync` 生成 `custom-yyyyMMdd-HHmmss-xxxx`（恢复内置默认 `builtin-v1`），重载 `_tagLibrary`/`_tagAssignments`。`AppViewModel.ApplyTagLibraryAsync` 先 `CancelQueuedRunsForLibraryChangeAsync` 将所有 queued AI run 标 cancelled+superseded，避免旧库任务回写；随后重建右侧标签、侧栏筛选、投影并通知当前版本，未重启也立即生效。
- **schema v7 迁移**：`image_tag_assignments.definition_hash TEXT NOT NULL DEFAULT ''`；v1–v6 自动升级，v5→v6 补 `tag_types.description`，v6→v7 加 `definition_hash` 并 `BackfillAssignmentDefinitionHashes` 从当前 `tag_types/tag_values` 计算回填（保留全部人工/AI 分配，旧分配不过期）。v1–v5 的一次升级测试现在最终 `user_version=7`；另有 v6→v7 回填测试。
- **验收**：核心第 12 组 `自定义标签库` 增补过期断言：类型名/说明修改 → ExpiredAssignments/ExpiredManualAssignments=1，旧 manual 仍在 DB 为过期 tombstone、不进入任务 existingTags；下次 `ApplyAiTagSuggestionsAsync` 清除过期并写新 AI 标签；值显示名称修改同样过期该值旧 manual，而同一类型中未改值的人工标签保持有效；恢复 builtin-v1 与移除类型/值级联仍覆盖。WPF `TagExpiryQa`（45 行 PASS，见 [tag-expiry-qa-results.txt](../tag-expiry-qa-results.txt)）真实打开结构化窗口，点真实 Add Type/Add Value 按钮编辑“画质（高清/普通/无）”、把内容里的“照片”改名“实拍照片”；预览过期 1 条人工；应用后右侧显示“过期 · 待更新”、选中“无”、不匹配旧标签筛选；断言 DB 仍有 tombstone；再真实 DSH CLI 更新该图 → 旧 manual 被清除并得到 `内容=动画（AI）`、`人物特写=无（AI）`、`画质=高清（AI）`；DB 无过期行且三条都有当前 hash。新截图 [09-tag-library-editor.png](../（截图未随仓库提供）)；阶段 13 `CustomQa` 36 行 JSON 窗口 QA 为历史记录。

### 2.2 双语显示与英文 key（阶段 15，schema v8）

- **数据模型**：`TagTypeDefinition` 增加 `NameEn = ""`；`TagValueDefinition` 增加 `NameEn = ""`。`Name` 为中文显示名（`name` 列）；`NameEn` 为可选英文显示名（`name_en` 列，`TEXT NOT NULL DEFAULT ''`）；`NameEnOrKey` 在 `NameEn` 空白时回退到英文 `key`。存储/API/AI 任务仍用英文 `Key`；AI job 的 `types[].nameEn`/`values[].nameEn` 也会带出（prompt 仍按中文 Name/description + 英文 key 解释）。
- **英文 key 约束**：沿用 `^[A-Za-z][A-Za-z0-9_-]{0,63}$`（ASCII 英文开头，只允许英文字母/数字/下划线/连字符）；编辑器新增类型/值自动生成 `new_type` / `option_1` / `value_1` 等英文占位 key。类型/值中文显示名必填；英文显示名 ≤80 字符、可选，同一类型内非空英文显示名不能重复（不区分大小写）。
- **内置双语种子**：Content 内容 / Close-up 人物特写；Photo 照片 / Animation 动画 / Screenshot 截图 / None 无；No close-up 无明显特写 / Foot 足部 / Hand 手部 / Chest 胸部 / None 无。`BuiltInTagLibrary.CreateLibrary()` 与 v8 新库直接写入双语名。
- **schema v8 / 迁移**：`tag_types.name_en`、`tag_values.name_en` 两列；v7→v8 添加列并把已有行填为英文 key，再把仍使用内置中文名的内置项覆盖成内置英文名；随后清空并按包含 `name_en` 的新算法重算所有 `image_tag_assignments.definition_hash`，保证升级不会把旧标签误判过期。v1–v7→v8 自动完成；`SchemaVersion=8`。
- **指纹与过期**：`ComputeDefinitionHash` 现在包含 `type.NameEn` 与 `value.NameEn`；因此修改英文显示名也会让旧标签过期（与中文名/说明/“无”标记修改同等）。改名/改说明的首次过期仍以 `ExpiredAssignments/ExpiredManualAssignments` 提示。
- **UI 语言切换**：`AppSettings.TagDisplayLanguage`（默认 `zh-CN`，英文 `en-US`）持久化在 settings.json；主窗口顶栏右侧“标签显示 中文 / EN”分段单选绑定 `IsChineseTagDisplay/IsEnglishTagDisplay`。`AppViewModel.IsEnglishTagDisplay` 切换时刷新 `TagFilters`、`SelectedPhotoTags`、头部/提示（Tag filters / Tags / Manual choice = Override / Clear / All / 来源徽标与 tooltip）并重建投影；切换即时生效且记住选择。此开关作用于**标签显示相关界面**（左右标签面板、筛选值与来源徽标），不是整个应用的完整多语言化；其余 UI 文案仍为中文。
- **结构化编辑器**：类型编辑区增加“中文显示名（必填）”“English name（留空用 key）”；值列表每行增加 `NameEn` 输入列（窗口加宽到 1160）；左侧类型摘要显示 `中文 / English`。JSON 导入导出增加 `nameEn` 字段（旧 JSON 无此字段时默认空、英文模式回退 key）。
- **验收**：核心第 12 组补充 JSON 往返 NameEn 和重复英文显示名拒绝；Catalog 组新增 v7→v8：为内置类型/值回填 Content/Photo/Close-up/No close-up，并断言按含 `nameEn` 新指纹重算后旧人工标签不过期。WPF `BilingualQa`（45 行 PASS，见 [bilingual-qa-results.txt](../bilingual-qa-results.txt)）真实结构化窗口按钮编辑 `quality/Quality`、`hd/高清/HD`、`normal/普通/Normal`，把 `photo` 改中文“实拍照片”+英文“Real Photo”；中文模式 `内容/实拍照片`，切 EN 后右侧 `Content = Real Photo/Animation/Screenshot/None`、左侧 `Content/Quality`、`All`、来源 `Expired · Pending update` 等；再切回中文并持久化 `zh-CN`；设置文件 `en-US` 持久化；再用真实 DSH 更新得到 `Content=Animation(AI)`、`Close-up=None(AI)`、`Quality=HD(AI)`，无过期行且指纹/name_en 完整。新截图 `10-tag-display-english.png`。

### 2.3 builtin-v2：基于 585 张样本的标签库升级（阶段 16）

- **依据**：用户图库 585 张（428 JPG / 148 PNG / 9 GIF，约 947 MB，全部来自 `<本地图库目录>`；竖图 304、横图 142、近似方形 114、长条 25；无有效标题/关键词/相机 EXIF；原仅 2 个内置类型、24 条 AI 标签）。等距抽样 400 张视觉观察：二次元女性角色插画为主，夹杂线稿/草稿、厚涂/3D、实拍、截图/文字/梗图，擦边/成人向不少。
- **用户审核后保留范围**：只升级 `content`，新增 `rating`，扩展现有 `closeup`；不加人数、性别、发色、发型、瞳色、表情、第二批场景/画风/氛围/姿态/题材/文字语言；服装、配饰等多标签种类先不做，下一步先支持多标签类型。
- **content（11 值）**：`photo` 照片/Photo、`illustration` 插画/Illustration、`anime_frame` 动画截图/Anime frame、`game_cg` 游戏CG/Game CG、`comic` 漫画/Comic、`sketch` 线稿草稿/Sketch、`render_3d` 3D渲染/3D render、`ui_screenshot` 界面截图/UI screenshot、`meme` 表情包梗图/Meme、`text` 文字文章/Text、`none` 无法判断/Unknown（isNone）。旧 `animation`、`screenshot` 删除（有旧分配会立即级联）；旧 `photo`/`none` 保留 key 但类型说明/值名变化使旧分配过期。
- **rating（4 值）**：`general` 全年龄/General、`suggestive` 色图/Suggestive、`explicit` 黄图/Explicit、`none` 无法判断/Unknown（isNone；仅缺失/未知，不是第四档）。描述要求按画面成人程度单选、只评画面不推断角色年龄；`general` 健康向无暴露/性暗示，`suggestive` 泳装/内衣/性感姿势/擦边，`explicit` 露骨性器官/性行为/R-18。关键词英文权衡：`general / suggestive / explicit`，中文名严格用用户给的“全年龄 / 色图 / 黄图”。
- **closeup（10 值）**：保留 `no_closeup/foot/hand/chest/none`，新增 `legs` 腿部/Legs、`thighs` 大腿/Thighs、`hips` 臀部/Hips、`armpits` 腋下/Armpits、`navel` 肚脐/Navel；同步扩写 description，旧 closeup 标签因此过期，下次更新重标。
- **builtin-v1 → v2 自动升级**：`BuiltInTagLibrary.Version = "builtin-v2"`；`LegacyV1Definitions` 保存旧种子的旧画面类型/旧说明/旧英文名用于识别。`LibraryService.InitializeAsync` 加载标签库后，若 `IsPristineLegacyV1(_tagLibrary)`（meta 版本 builtin-v1 且定义完全等于旧种子），自动 `ApplyTagLibraryAsync(BuiltInTagLibrary.CreateLibrary(), BuiltInTagLibrary.Version)`：保留已有同 key TypeId/ValueId、加 rating、移除旧值、旧说明变更分配按过期处理；自定义库（version 非 builtin-v1 或定义不同）不动。`BackfillEnglishDisplayNames` 同时参考 LegacyV1 与新 Definitions，防止旧 animation/screenshot 英文名回填不全。
- **验收**：核心 12 组更新并全过（新库 3 类型、content 新值/rating/扩展 closeup、旧 builtin-v1→v2 自动升级及过期重标、v7→v8 迁移；测试中全人工跳过也加 rating manual）。`TaxonomyQa` 40 行 PASS（见 `docs/taxonomy-qa-results.txt`）：真实 585 张、rev23 的 builtin-v1 快照经 `LibraryService.InitializeAsync` 自动升 v2→3 类型、revision24；旧 24 条分配中移除的 animation 级联、剩 14 条全部过期；对新场景追加 `illustration/legs/suggestive` 后 3 条当前 AI 标签；另开一个全新 WPF 小图库加 1 张 demo 图，用真实 DSH 更新得到 `内容=插画(AI)`、`人物特写=无(AI)`、`内容分级=全年龄(AI)`，右侧和筛选都出现 rating/新值。

### 2.4 多选标签类型（阶段 17，schema v9）

- **类型配置**：`TagTypeDefinition.MultiSelect`（默认 false），`tag_types.multi_select INTEGER NOT NULL DEFAULT 0`；`TagLibraryConfigType.MultiSelect` / JSON 字段 `multiSelect`；`TagLibraryEditorViewModel` 类型编辑器增加“允许多选”复选框，`BuildTypes`/`ApplyTagLibrary`/`LoadTagLibrary`/`SeedTagLibraryIfEmpty` 全链路读写。原有 builtin-v2 的 `content/closeup/rating` 保持单选；多选是通用能力，可在编辑器给新建或现有类型勾选（本次未新增内置服装/配饰类型）。标签库校验仍要求每个类型恰有一个 `isNone` 值；多选语义中“无”与正选互斥。
- **Schema v9 / 迁移**：`SchemaVersion=9`；`tag_types` 增加 `multi_select` 列；`image_tag_assignments` 主键从 `(image_id,type_id)` 重建为 `(image_id,type_id,value_id)`，保留所有列/外键/索引。`UpgradeSchema` 对 `<9`：补 `multi_select`（旧单选行全为 0）、若主键列数不是三则建新表复制旧行→DROP 旧表→RENAME→重建 value 索引；旧行继续经过 v8 迁移（其中 `<8` 会在 hash 回填前先确保 `multi_select` 已存在，避免旧 v7 库报 no such column）。`BackfillAssignmentDefinitionHashes` 读取 `MultiSelect`；定义哈希只对多选追加 `\nselection=multi`，故旧单选哈希/旧标签仍有效，单选↔多选会过期该类型旧分配。`SaveTagAssignments` 改为按 `(image,type)` 先删后插整组，`ApplyAiTagSuggestionsAsync/ApplyAiTagRunResult` 的 AI 替换按类型删除旧 AI 行后插入新集合，`DeleteTagAssignments`/`LoadTagAssignments` 仍按 triple 工作。
- **手动交互**：`LibraryService.SetImageTypeTagsAsync`（完整人工集合）、`SetImageTagAsync`（单选/单个替换兼容）、`ToggleImageTagAsync`（多选：基于当前有效集合切换；点击 none 只选 none，移除最后一个正选回落 none；写入整组 manual 行）。`AppViewModel.RefreshSelectedPhotoTags` 对多选逐行计算有效 selected；`PhotoTagValue_Click` 仍走 `SetPhotoTagAsync`，多选时调用 Toggle。`TagOptionViewModel/TagTypeViewModel.IsMultiSelect` 控制右侧 Checkbox/单选 RadioButton 的模板切换；`Theme.xaml` 新增 `SegmentedCheckStyle`。任一有效 manual 行使整个多选类型成为人工 Override（`ResolveAiAssignments` 的 manualKeys 按 `(image,type)` 级别跳过），AI 不增删替换其中任何值。
- **AI jobs**：`TaggingJobType.MultiSelect`、`TaggingJobDocument.Instructions` 与 `DshCliTagWorker.BuildPrompt` 说明：`multiSelect=false` 每类型恰好一个 value；`true` 可对同一 `type` 返回多个不同 `value` 的条目，没有适用值才返回 `isNone` 且不能混用。`TaggingJobCodec.ToSuggestions` 校验：同图同类型重复值、单选类型多值、多选 none+正选混用均使整份结果无效（整批不应用）。`ResolveAiAssignments` 对单选仍取最后一个有效值，对多选取该类型全部去重正选值（有 none 则只取 none）；`ApplyAiTagSuggestionsAsync`/`ApplyAiTagRunResultAsync` 以整组替换写入多行并 `ReplaceMemoryAssignments`。`TaggingJobCodec.CreateJob` 的 `existingTags` 列出多选 manual 的多行，DSH prompt 对 manual 行按整类型跳过。
- **筛选/UI**：`AppViewModel._tagFilters` 从 `Dictionary<int,int>` 改为 `Dictionary<int,HashSet<int>>`；`TagFilterTypeViewModel/TagFilterOptionViewModel.IsMultiSelect` + `ToggleTagFilter`。右侧多选行用 Checkbox 样式并显示多个选中；左侧多选类型同样是 Checkbox 样式，**同类型所选值 OR**、不同类型 AND；“全部”/`ClearTagFilters` 清除该/全部类型筛选；`MatchesTagFilters` 对多选有效集合取交集判定，过期/未标注按 none。`RebuildTagFilters` 清理无效值，保持单选类型原有 RadioButton 行为。`ClearTagFilters` 恢复全部。
- **验收**：核心新增第 13 组 `TestMultiSelectTags`（真实临时 WPF 数据）：创建 `outfit` 多选类型；JSON 往返 MultiSelect；job 携带标记；`SetImageTypeTagsAsync` 写两条；Toggle 追加/移除/无互斥；AI 同时写两个值、改判 none、人工 Override 阻止 AI；existingTags 两行 manual；ToSuggestions 接受多选多值并拒绝 none+正选/单选多值；实际 `AiTagQueueService` 轮询两次多选结果（含旧多值替换）；值改名只过期单值、 sailor 仍有效，下次 AI 更新重写两条；schema v7→v9 模拟旧单主键重建。另 `MultiTagQa` 80 行 PASS（`docs/multitag-qa-results.txt`）：真实 585 图 v8 rev24 快照升至 v9 保留 585/24/3 类型/14 过期行；全新 WPF+自定义多选 `scene_elements`（sky/building/night/water/none）验证右侧 checkbox 默认无、人工点击追加/取消/回落无、b 人工单值、筛选 OR（sky→a，sky+building→a+b，building→b，Clear→3）、编辑器真实 window 复选框 checked、真实 DSH CLI 1 个 run 返回 `天空 / 建筑 / 夜色 / 水面` 四个 AI 多选并逐行入库；截图 `（截图未随仓库提供）`。

### 2.5 builtin-v3：P0 + P1 内置多选词表（阶段 18，schema 仍 v9）

用户审核意见：“P0 和 P1 都加一下”。`BuiltInTagLibrary` 结构：`LegacyV2Definitions` 保存原 builtin-v2 的 3 个单选类型（与阶段 16 完全一致，用于识别 pristine v2）；`MultiSelectDefinitions` 为本次 8 个多选类型；`Definitions` = `LegacyV2Definitions.Concat(MultiSelectDefinitions)`；`SeedType.MultiSelect` 写入 `tag_types.multi_select`（`SeedTagLibraryIfEmpty` 绑定而非硬编码 0）。`Version="builtin-v3"`、`LegacyV2Version="builtin-v2"`；`CreateLegacyV2Library`/`IsPristineLegacyV2` 与 v1 检测并存。`LibraryService.InitializeAsync` 对 pristine builtin-v1 **或** builtin-v2 自动 `ApplyTagLibraryAsync(CreateLibrary(), "builtin-v3")`；自定义库不动。原 3 类型定义/哈希不变，所以已有有效旧标签保持有效/原过期 tombstones 保持过期；新 8 类型无旧分配，等待 AI 或人工标注。

合计：**11 个类型**（3 单选 + 8 多选），**190 个值**（原 25 + 新 165，其中新多选 157 positive + 8 none）。内置新多选中文名/英文名/description 均已填好；所有正选 key 为 ASCII snake_case，每个类型恰有一个 `none` 无。判定/过期/人工 Override/筛选/AI 多值规则完全沿用 §2.4（人工多选冻结整个类型；同类型筛选 OR、跨类型 AND）。

| 类型 key | 中文 / English | 正选+none | 值 keys（中文名；`none` 为无/None，isNone） |
|---|---|---:|---|
| `outfit` | 服装 / Outfit | 28+1=29 | `school_uniform`校服、`sailor_uniform`水手服、`gym_uniform`体操服、`school_swimsuit`死库水、`maid`女仆装、`nurse`护士装、`miko`巫女装、`nun`修女服、`cheongsam`旗袍、`kimono`和服、`yukata`浴衣、`dress`连衣裙/洋装、`wedding_dress`婚纱、`lolita`洛丽塔洋装、`gothic_lolita`哥特萝莉、`one_piece_swimsuit`连体泳衣、`bikini`比基尼、`leotard`紧身连体衣、`bunny_girl`兔女郎、`lingerie`内衣/情趣内衣、`sleepwear`睡衣、`casual`日常便服、`suit`正装/西装、`sportswear`运动服、`armor`盔甲、`fantasy_costume`奇幻服装、`magical_girl`魔法少女装、`military_uniform`军装、`none`无 |
| `accessories` | 配饰 / Accessories | 23+1=24 | `glasses`眼镜、`sunglasses`太阳镜、`mask`口罩/面罩、`eyepatch`眼罩、`blindfold`遮眼布、`hat`帽子、`hair_ornament`发饰/发带、`ribbon`蝴蝶结/丝带、`crown`王冠/头冠、`veil`面纱、`choker`颈链/颈圈、`necklace`项链、`earrings`耳饰、`gloves`手套、`stockings`长筒袜、`thighhighs`过膝袜、`pantyhose`连裤袜、`garter_belt`吊袜带、`boots`靴子、`high_heels`高跟鞋、`bag`包/书包、`headphones`耳机、`scarf`围巾、`none`无 |
| `character_features` | 角色特征 / Character features | 9+1=10 | `animal_ears`兽耳、`tail`尾巴、`horns`角、`halo`光环、`wings`翅膀、`fangs`尖牙、`pointed_ears`尖耳/精灵耳、`mechanical_parts`机械部件、`nonhuman_skin`异色/非人皮肤、`none`无 |
| `pose_action` | 姿势与动作 / Pose & action | 23+1=24 | `standing`站姿、`sitting`坐姿、`lying`躺姿、`leaning`倚靠、`squatting`蹲姿、`kneeling`跪姿、`walking`行走、`running`奔跑、`jumping`跳跃、`back_view`背影、`looking_back`回眸、`looking_at_viewer`看向镜头、`arm_up`抬手/举臂、`peace_sign`比耶、`waving`挥手、`hand_on_hip`叉腰、`arms_crossed`抱臂、`reaching_out`伸手、`hugging`拥抱、`holding_object`拿着物品、`eating_drinking`吃喝、`fighting`战斗、`dancing`跳舞、`none`无 |
| `props` | 道具 / Props | 14+1=15 | `sword`刀剑、`gun`枪械、`other_weapon`其他武器、`umbrella`伞、`flower`花、`book`书、`phone`手机、`food_drink`食物/饮料、`plush_toy`毛绒玩偶、`instrument`乐器、`vehicle`车辆/交通工具、`lantern`灯笼、`candle`蜡烛、`skull`骷髅、`none`无 |
| `scene` | 场景元素 / Scene elements | 21+1=22 | `outdoors`户外、`indoors`室内、`sky`天空、`clouds`云、`night`夜晚、`sunset`日落/黄昏、`rain`雨、`snow`雪、`nature`自然、`forest`森林、`water`水面/海、`beach`沙滩、`sakura`樱花、`city`城市/街景、`classroom`教室、`bedroom`卧室、`onsen`温泉/浴场、`stage`舞台、`ruins`废墟、`space`星空/宇宙、`abstract_background`抽象/纯色背景、`none`无 |
| `theme` | 主题与世界观 / Theme & setting | 17+1=18 | `modern`现代、`school`校园、`fantasy`奇幻、`sci_fi`科幻、`cyberpunk`赛博朋克、`medieval`中世纪、`japanese`和风、`chinese`中国风、`western`西式、`idol`偶像/演出、`festival`祭典/节日、`christmas`圣诞、`halloween`万圣节、`battlefield`战场、`horror`恐怖、`daily_life`日常、`historical`历史、`none`无 |
| `adult_elements` | 成人元素 / Adult elements | 22+1=23 | `cleavage`低胸/乳沟、`panty_shot`走光/裙底视角、`partial_nudity`半裸/部分裸露、`nudity`全裸、`wet_clothes`湿衣、`see_through`透色/透视、`undressing`脱衣/解扣、`open_clothes`敞开衣襟、`bondage`束缚/捆绑、`petplay`宠物扮演、`sex_toy`性玩具、`masturbation`自慰、`oral_sex`口交、`paizuri`乳交、`handjob`手交、`footjob`足交、`vaginal_sex`插入式性交、`anal_sex`肛交、`group_sex`多人性行为、`ahegao`阿黑颜、`orgasm`高潮、`tentacles`触手、`none`无 |

- **判定说明**：各类型 description 已在种子中逐 key 解释。`outfit` 优先具体子类、普通项才用 `school_uniform`/`dress`/`casual`，配饰/武器不算；`accessories` 只算穿戴配饰、雨伞在 `props`；`character_features` 不算普通发饰/表情；`pose_action` 可同时选姿势+眼神+手势；`scene` `outdoors/indoors` 通常只选一个、纯色/抽象背景 `abstract_background`；`adult_elements` 仅在明显可见时选，`rating` 独立定档。8 类都是 `MultiSelect=true`；原 `content/closeup/rating` 为 false。
- **验收**：核心 Release **13 组**通过（更新默认类型计数 3→11、新增 8 类值数/多选模式/中英文名/description 断言、v1→v3 与 v2→v3 自动升级测试、保留旧内容/照片标签有效、AI 写 outfit 两值；旧测试的 `scene`/`outfit` 自定义 key 改为 `scene_test`/`outfit_test` 避免冲突；全人工跳过 b 现对全部 11 类型设置 manual）。`BuiltinV3Qa` **72 行 PASS**（`docs/builtinv3-qa-results.txt`）：真实 585 张 schema v9 rev24 builtin-v2 快照升 v3→11 类型、3 单选+8 多选、8 多选值数 29/24/10/24/15/22/18/23、revision 25、14 条旧过期保留；全新 WPF+builtin-v3 验证右侧 11 行（8 多选 Checkbox+3 单选）、sidebar 11 筛选项、内置 `outfit` 人工点选水手服+女仆装两条写入 SQLite/切换/筛选 OR/Clear、编辑器加载和 BuildTypes 保留多选；真实 DSH CLI 处理 b.jpg：`内容=插画 AI / 人物特写=无 AI / 内容分级=全年龄 AI / 服装=无 AI / 配饰=无 AI / 角色特征=无 AI / 姿势与动作=无 AI / 道具=车辆/交通工具 AI / 场景元素=户外·天空·日落/黄昏·水面/海·城市/街景 5 个 AI 值 / 主题与世界观=现代 AI / 成人元素=无 AI`，各多选行数/选中一致，旧 manual outfit on a 保留；截图 `（截图未随仓库提供）`。

### 2.6 builtin-v4：closeup 改多选 + 新增 foot_decor 足部装饰（阶段 19，schema 仍 v9）

用户改动：1) “身体特写部分改成多选”；2) “添加单独的足部装饰分类，分棉袜、黑丝、白丝、其他颜色丝袜、裸足、各类鞋等，详细信息你来填”。实现不增 schema 列（仍 v9）；`Version="builtin-v4"`、`LegacyV3Version="builtin-v3"`；`LegacyV3Definitions = LegacyV2Definitions.Concat(MultiSelectDefinitions).ToArray()` 保留原 v3 种子；`IsPristineLegacyV3` + `CreateLegacyV3Library` 纳入自动升级（pristine v1/v2/v3 均自动升 v4，自定义库不动）。

- **closeup 改多选**：`Definitions` 中 closeup 继承 v2 旧值并把 `MultiSelect=true`，description 改为多选说明：foot/hand/chest/legs/thighs/hips/armpits/navel 可同时选（例如 foot + legs）；`no_closeup`=有人物但无明显身体部位特写，与任何身体部位特写互斥（description 明确约束）；`none`=无人物/不适用/无法判断（系统 isNone，与任何值不同选）。旧 closeup 单选的分配因多选标记/说明变化而过期（下次对应图片 AI 更新清理并重标）；新多选可用人工点选多个部位。
- **新类型 `foot_decor` 足部装饰 / Footwear & hosiery**（MultiSelect=true，17 正选+`none`=18）：`cotton_socks` 棉袜 / Cotton socks；`black_stockings` 黑丝 / Black stockings；`white_stockings` 白丝 / White stockings；`other_color_stockings` 其他颜色丝袜 / Other color stockings；`thighhighs` 过膝袜 / Thigh-highs；`garter_belt` 吊袜带 / Garter belt；`tabi_socks` 足袋 / Tabi socks；`barefoot` 裸足 / Barefoot；`high_heels` 高跟鞋 / High heels；`mary_janes` 玛丽珍鞋 / Mary Jane shoes；`loafers` 乐福鞋 / Loafers；`sneakers` 运动鞋 / Sneakers；`boots` 靴子 / Boots；`sandals` 凉鞋 / Sandals；`slippers` 拖鞋 / Slippers；`japanese_sandals` 木屐/草履 / Geta & zori；`other_shoes` 其他鞋 / Other shoes；`none` 无 / None（isNone）。description 明确：白棉袜选 cotton_socks 不选 white_stockings；黑丝/白丝/其他颜色丝袜包含透肉丝袜/连裤袜/长筒袜；thighhighs 可叠颜色/材质；garter_belt/tabi 可叠；barefoot 不与任何袜/鞋同选；袜/丝袜+鞋可组合（如 black_stockings + high_heels），同一双脚只选最符合的颜色/材质鞋袜项；无脚/无法判断选 none。
- **accessories 去重**：原 accessories 的 `stockings` / `thighhighs` / `pantyhose` / `garter_belt` / `boots` / `high_heels` 移出（袜/丝袜/吊袜带/鞋履统一由 foot_decor 表达；`stockings`/`pantyhose` 语义由黑丝/白丝/其他颜色丝袜、过膝袜等覆盖），accessories 改为 17 正选+`none`=18（glasses、sunglasses、mask、eyepatch、blindfold、hat、hair_ornament、ribbon、crown、veil、choker、necklace、earrings、gloves、bag、headphones、scarf、none）。description 更新说明“袜子/丝袜/吊袜带/鞋履/裸足归 foot_decor”。移除的 accessories 值旧分配级联删除；剩余 accessories 行因 description 变化而过期；其他未改类型定义/hash 不变，有效标签仍有效。
- **总表**：12 类型（content、rating 2 个单选 15 值；closeup、foot_decor、outfit、accessories、character_features、pose_action、props、scene、theme、adult_elements 10 个多选 187 值）=202 值。新增 foot_decor 是独立内置多选；未改 `content`/`rating` 词表或其他类型。
- **验收**：Release 核心 **13 组**全过；新增/更新断言：默认 12 类型、multiExpect 含 closeup(9)/foot_decor(17)/accessories(17) 等，foot_decor 17 键，accessories 无旧 6 键，v1/v2→v4、pristine v3→v4 自动升级（旧 content photo 仍有效、旧 closeup/accessories 过期、closeup 可写 foot+chest 两行、foot_decor 可写黑丝+高跟鞋两行）；`BuiltinV4Qa` **90 行 PASS**（`docs/builtinv4-qa-results.txt`）：真实 585 图 builtin-v3 rev30 快照（75 分配：62 active/13 expired）升级到 v4 rev31、12 类型（2 单选+10 多选）、closeup 10 值/foot_decor18/accessories18；未受影响 active 50 保留，旧 closeup/accessories active 过期，75 行中 2 条旧 accessories thighhighs 级联删除后 73 行（50 active/23 expired）；新 foot_decor 无旧标签；在真实快照副本上验证 closeup 手工 foot+chest 两行、foot_decor 手工 black_stockings+high_heels 两行。全新 WPF+builtin-v4：右侧 12 行（10 多选 Checkbox+2 单选）、sidebar12 组；closeup 人工足部+胸部、foot_decor 人工黑丝+高跟鞋，切换/筛选 OR/Clear，编辑器 12 类及 BuildTypes 保留模式；真实 DSH 处理 b.jpg 返回全部 12 类 AI（closeup=无、foot_decor=无，其余如场景元素 5 值、道具车辆等），`已应用1失败0`，各多选 DB 行数=UI 选中数，a 的 closeup/foot_decor 手工双选保持；截图 `（截图未随仓库提供）`。

## 3. SQLite schema v4 标签表（当前 schema v9 另加 AI 台账、description、definition_hash、name_en 与 multi_select）

```sql
tag_types(
  type_id INTEGER PRIMARY KEY AUTOINCREMENT,
  key TEXT NOT NULL UNIQUE, name TEXT NOT NULL, name_en TEXT NOT NULL DEFAULT '',
  description TEXT NOT NULL DEFAULT '',
  display_order INTEGER NOT NULL DEFAULT 0)
tag_values(
  value_id INTEGER PRIMARY KEY AUTOINCREMENT,
  type_id INTEGER NOT NULL REFERENCES tag_types(type_id) ON DELETE CASCADE,
  key TEXT NOT NULL, name TEXT NOT NULL, name_en TEXT NOT NULL DEFAULT '',
  is_none INTEGER NOT NULL DEFAULT 0, display_order INTEGER NOT NULL DEFAULT 0,
  UNIQUE(type_id,key), UNIQUE(type_id,name), UNIQUE(type_id,value_id))
CREATE UNIQUE INDEX idx_tag_values_one_none ON tag_values(type_id) WHERE is_none = 1;

image_tag_assignments(
  image_id TEXT NOT NULL REFERENCES images(image_id) ON DELETE CASCADE,
  type_id INTEGER NOT NULL,
  value_id INTEGER NOT NULL,
  assigned_by TEXT NOT NULL CHECK(assigned_by IN ('ai','manual')),
  assigned_utc_ticks INTEGER NOT NULL,
  confidence REAL,
  definition_hash TEXT NOT NULL DEFAULT '',
  PRIMARY KEY(image_id,type_id),
  FOREIGN KEY(type_id,value_id) REFERENCES tag_values(type_id,value_id) ON DELETE CASCADE)
```

- 每个图片/类型最多一行分配（单值）；`assigned_by='manual'` 是人工 Override，`ai` 为自动。`confidence` 为 AI 的 0..1 置信度（人工为 null）。`definition_hash` 是分配时该值的内容指纹；与当前定义不匹配即为过期（见 §2.1）。
- 删除图片/来源时分配随外键级联删除；移除来源的 re-home 保留 ImageId，因此标签保留。
- 旧的占位 `tags` / `image_tags` 表（初版未使用）在 v4 升级中删除，替换为上述类型化表。
- 写标签与写索引共用事务/revision/备份机制：`SqliteCatalogStore.SaveTagAssignments` 先备份当前 `library.prev.sqlite`，在一个 `BEGIN IMMEDIATE … COMMIT` 中 upsert 分配、更新 `meta.saved_at/revision`；失败回滚。
- 迁移：标签表在 schema v4 引入；v5 增加 `ai_tag_runs`/`ai_tag_run_images`；v6 增加 `tag_types.description`；v7 增加 `image_tag_assignments.definition_hash`；v8 增加 `tag_types.name_en` / `tag_values.name_en` 并重算包含 nameEn 的定义指纹；当前 `SchemaVersion=9`，再增加 `tag_types.multi_select` 并把 `image_tag_assignments` 主键扩为 `(image_id,type_id,value_id)` 支持同图同类型多行。v1–v8→v9 自动在一个事务中升级（保留已有分配；旧单选哈希不变）。`IsValidStore`/`IsHealthyDatabase` 接受 v1–v9。

## 4. Core API

`LibraryService` 新增并公开：

| API / 属性 | 说明 |
|---|---|
| `TagLibrary TagLibrary` | 当前类型/值定义（包含 `NoneValue`）。启动/切换 Store 后读取 |
| `IReadOnlyList<ImageTagAssignment> TagAssignments` | 当前所有显式分配（人工/AI、时间、置信度） |
| `SetImageTagAsync(imageId,typeId,valueId)` | 人工选择某个类型值（包括“无”），写 `assigned_by=manual`；成为永久 Override。校验图片存在、值属于类型 |
| `ApplyAiTagSuggestionsAsync(IReadOnlyList<TagSuggestion>)` | 按标签 key 解析 AI 建议（`ImageId, TypeKey, ValueKey, Confidence`）；跳过 `manual` 的同一图片/类型；未标注或已有 `ai` 的按建议写入（置信度夹到 0..1）；未知图片/未知 type/value 计入 `UnknownCount` 而不异常；返回 `TagApplyResult(AppliedCount,SkippedManualCount,UnknownCount,Errors)` |

`TaggingJobCodec`（`PicViewer.Core.Models`）提供 JSON 接口：

- `CreateJob(library, generatedAt)` → `TaggingJobDocument`
- `JsonOptions`（camelCase、允许注释/尾逗号、Unicode 不转义）
- `ToSuggestions(resultDoc, library, errors)`：校验 schemaVersion/库版本/type/value，任一错误返回空建议；CLI 遇错整批不写入。

## 5. AI 打标接口（命令行）

> GUI 与 CLI 共用同一个 StoreLock：执行命令前请先关闭喵喵图库窗口（另一个实例占用会返回 `StoreInUseException`，退出码 1）。默认使用当前 ConfigRoot 的 bootstrap 活动 Store；`--data-dir <目录>` 可指向隔离数据目录。`MeowGallery.exe` 是 GUI 程序，请用 `--tag-report <文件>` 获取机器可读结果。

### 5.1 导出任务（交给 AI / 我）

```powershell
MeowGallery.exe --export-tag-job "C:\temp\tag-job.json" --tag-report "C:\temp\tag-export-report.json"
```

`tag-job.json` 关键结构：

```json
{
  "schemaVersion": 1,
  "kind": "MeowGallery.TagJob",
  "generatedAt": "2026-12-18T19:00:00+08:00",
  "libraryVersion": "builtin-v1",
  "types": [
    { "key": "content", "name": "内容",
      "values": [
        { "key": "photo", "name": "照片", "isNone": false },
        { "key": "animation", "name": "动画", "isNone": false },
        { "key": "screenshot", "name": "截图", "isNone": false },
        { "key": "none", "name": "无", "isNone": true }
      ]
    }
  ],
  "images": [
    { "imageId": "…Guid N…", "path": "C:\\Photos\\a.jpg", "fileName": "a.jpg",
      "width": 4032, "height": 3024, "fileSize": 123456,
      "existingTags": [
        { "type": "content", "value": "photo", "source": "manual", "confidence": null }
      ]
    }
  ]
}
```

`types` 是完整标签库配置（含每个值的 key/名称/isNone）；`images` 是所有当前索引图片的稳定 `imageId`、原图绝对路径（只读引用，供 AI 查看图片）、尺寸/大小、现有标签（含 manual/AI 来源与置信度）。导出的任务文件不会复制原图。它包含原图路径/元数据，请按本地隐私数据保管。

### 5.2 写回 AI 结果

AI 输出 `tag-result.json`（每张图可只给部分类型；未出现的图片/类型保持不变）：

```json
{
  "schemaVersion": 1,
  "libraryVersion": "builtin-v1",
  "items": [
    {
      "imageId": "…job 中的 imageId…",
      "tags": [
        { "type": "content", "value": "photo", "confidence": 0.98 },
        { "type": "closeup", "value": "none", "confidence": 0.99 },
        { "type": "closeup", "value": "foot", "confidence": 0.86 }
      ]
    }
  ]
}
```

（示例里 closeup 出现两次仅为了说明值名；实际每个 image/type 建议只给一个，若有重复后者覆盖前者。）

```powershell
MeowGallery.exe --apply-tags "C:\temp\tag-result.json" --tag-report "C:\temp\tag-apply-report.json"
```

写回规则与报告：

- `schemaVersion` 必须为 1；若提供 `libraryVersion` 必须与当前标签库版本一致；未知 type/value 或无效 JSON → 整批拒绝，退出码 1，数据库不变，错误写报告。
- 对同一图片/类型已有人工 `manual` 标签（即使人工选的是“无”）→ **跳过**，计入 `skippedManual`。没有人工标签的（包括已有 AI）→ upsert 为 AI 值，计入 `applied`；`confidence` 夹到 0..1。
- 建议中的 `imageId` 不在当前图库 → 计入 `unknown`，不影响其他合法建议。
- `tag-report` 示例：`{"ok":true,"command":"apply-tags","resultPath":"…","applied":3,"replacedAi":3,"skippedManual":3,"unknown":0,"libraryVersion":"builtin-v1"}`；失败为 `{"ok":false,"error":"…","errorType":"…"}`。
- 导出/应用后再次导出，任务的 `existingTags` 会显示 `source` 为 `ai` 或 `manual`。

### 5.3 当前是否已有自动视觉识别模型

应用本身不包含/下载视觉模型；接口只负责把**图片路径 + 标签库配置**组成任务文件，以及校验/写回外部 AI（例如你把该任务交给我的视觉分析）给出的结果。AI 可以读取本机任务列出的路径图片；AI 不需要也不应该修改原图。

## 6. UI

- **右侧“照片详情 → 标签”**：在图片格式/大小 chips 之下、拍摄与来源之上。按类型分组显示一排 `RadioButton`（与全应用一致的分段样式）；选中的值由有效分配决定（无显式分配时高亮“无”）。右侧小徽标：`未标注` / `AI` / `人工 · Override`，悬停说明人工 Override 不会被 AI 覆盖。点击任何值（包括“无”）即调用 `SetPhotoTagAsync` 写入 `manual`，哪怕当前值相同也会把它从“AI/未标注”升级为人工 Override。
- **左侧“标签筛选”**：来源列表/添加按钮下方。每个类型一行（名字 + 清除全部筛选链接），选项为 `全部` + 该类型所有值（含“无”）。选择后 `RebuildProjection` 同时套用来源筛选、标签筛选（多类型 AND）和排序；被筛选掉的选中图会按原逻辑自动切到剩余首张。点击“清除”恢复全部。
- 筛选使用有效值：某图某类型没有显式分配时按该类型的 `NoneValue` 比较；因此“特写=无”包含所有没有特写分配的图，“内容=无”包含未设置内容类型的图。
- 空结果时沿用现有空状态；标签区在无选中照片时清空。标签展示/选择只写 SQLite，不会修改原图或内嵌元数据。

## 7. 自动化与验收覆盖

- 核心自动化第 10 组 `标签系统`：
  - 新建库种子化 `builtin-v1`；内容/人物特写两种类型；每个类型唯一“无”；值名称/key 完整。
  - 人工设置内容=照片、特写=无（人工无）、内容=截图写入 `manual`；AI 建议遇到 3 个人工类型全部跳过，只为未分配类型 a 特写=足部写 `ai` 并保存置信度 0.83；未知类型/未知图片计入 `Unknown`；无建议图片保持未显式分配。
  - 第二遍 AI 可替换自己的旧值（a 特写 足部→胸部，置信度夹到 1；c 内容=截图，负置信度夹到 0），仍跳过人工；AI 之后人工选择手部成为 Override，下一遍 AI 被跳过。
  - 重启后标签库/分配/manual 标志/置信度保持；删除图片级联清除其标签但其他图片标签保留。
  - JSON 接口：`CreateJob` 导出库版本/类型/每类型无属性/图片路径/宽高/现有人工标签；任务 JSON 序列化反序列化往返；结果 JSON 解析出 4 条建议并应用（3 applied，1 skippedManual）；未知值/版本不一致的校验错误返回空建议。
  - 打标签/重启/接口写回后原图 SHA-256 不变。
- SQLite Catalog 组：schema v1/v2/v3/v4/v5→v7、v6→v7（历史版本补 kind/exclusions/类型化标签表/AI 台账/description；v7 加 `definition_hash` 并从当前类型/值回填）自动升级测试（保留来源/图片/单文件 kind/StoreId/已有标签/人工分配，种子化标签库，旧占位 tags 表删除，user_version=7，新库每个类型一个无属性）。
- 临时 WPF STA `TagQa`（Release `MeowGallery.dll`，真实 MainWindow）：选中照片右侧有 2 个类型行；未标注默认选中“无”、来源“未标注”；人工点击/VM 设置内容=照片 后显示 `人工 · Override`；选“内容=照片”筛选只留 a.jpg，选“全部”恢复 3 张；选“人物特写=无”包含未标注；b 设置特写=足部后从“无”筛选中消失、选择“足部”仅留 b.jpg；内容=照片 AND 特写=足部为 0；清除恢复 3 张/全部选中；真实 MainWindow 可见且绑定正常。
- CLI 端到端（Release `MeowGallery.dll`，隔离 data-dir）：
  - `--export-tag-job` 退出码 0，报告 `libraryVersion=builtin-v1,typeCount=2,imageCount=3`；导出标签类型/值/名称、三张图片路径/尺寸、现有人工标签 correct。
  - 依据任务生成结果 JSON 后 `--apply-tags`：`applied=3, skippedManual=3, unknown=0`；再次导出显示 a.jpg `content=photo(manual), closeup=foot(ai)`，b.jpg 两项仍 `manual` 未被覆盖，c.png `content=animation(ai), closeup=none(ai)`。
  - 含未知 value `content/bogus` 的结果：退出码 1，报告 `ok=false` 与明确错误，整批不写入。

## 8. 已知边界

- 暂无标签库配置 UI/配置导入；当前默认定义在代码中（DB 存储完整类型/值/顺序/无标志，接口和 UI 都读取 DB）。
- 每类型单选；暂无多选/排序/颜色/自定义命名界面；默认库之外的值需改种子定义或后续配置功能。
- 标签库版本 `builtin-v1` 为内置初始版本；未来修改标签库时应递增版本并设计旧分配迁移/清理。
- 无内置视觉模型；AI 通过 JSON 文件交换，需要用户把任务交给外部模型并导入结果。AI 结果不会自动后台运行。
- CLI 与 GUI 共用 StoreLock，不能同时打开；请关闭窗口后执行命令（或指定另一个隔离 `--data-dir`）。
- 选择人工值后没有“恢复为 AI”UI；目前人工 Override 永久保留直到该图片被删除/来源移除（后续可加清除 Override）。
