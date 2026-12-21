# 从喵喵图库右键自动调用 DSH：可行性与接入方案分析

> 状态：分析稿（2026-12-19）；**后续决定采用 C 方案并已实现**：用户选择“一步到位”先接入独立 DSH CLI headless，见 [DSH CLI 内置 AI 标签处理器（C 方案实现记录）](dsh-cli-integration.md)。下文保留 A/B/C 比较、准确性与安全边界分析；§7 的待确认项是当时记录。
> 现场核对：运行中的 DSH Desktop **0.3.0-rc.4**（loopback Web GUI 由每次启动动态给出），`cordis_inspect` 可见 Host 服务；已有图库自动标签文件队列见 [ai-integration.md](ai-integration.md)。

## 1. 结论先行

**可行，但推荐“DSH 侧插件主动消费喵喵图库 outbox，并写回 inbox”，不建议让喵喵图库直接调用当前聊天会话，也不建议把模型/浏览器登录 token 硬接到 WPF 里。**

从用户体验看，两种方式都能做到“右键 → 自动完成打标签 → 写回”：

- 喵喵图库右键只负责**入队**（现在已经实现）。
- 在 DSH Desktop 中安装一个很小的 **Host-only 插件 worker**：它主动轮询 `StoreRoot\ai-bridge\outbox`，读取 job，用 DSH 当前的模型/凭据和视觉输入能力判断标签，写出 `inbox\<runId>.json`，由喵喵图库现有轮询校验并原子写回 SQLite。
- 这正好是用户所说的“**从 DSH 主动拉起（消费）标签写入**”。它复用已经做好且测试过的 outbox/inbox、runId、人工 Override、失败归档，不需要新的入站 HTTP 服务、端口探测或登录 token；DSH 没开时任务留在队列里，不丢。
- 如果以后希望右键立即知道“DSH 是否在线/已被接收”，可在此 worker 上增加一个只用于唤醒/状态查询的 loopback 路由（可选，不是第一版必需）。

**不建议**把右键请求注入当前的对话 Session（也就是现在这个聊天窗口）：

- 当前 Session 是用户共用会话，可能正忙、正在审批或被用户阅读；任务会排在对话消息后面、污染上下文，结果也难以成为稳定的机器协议。
- 我们的当前会话是 Pterodactyl/PTC 工具环境，不是一个可以长期当作后台 worker 的进程。
- DSH 的 `sessionController.prompt/wait/observeEvent` 确实存在，但它是 Web GUI 的 Host Remote 面，外部 WPF 要拿到 owner 登录 cookie/token 并跟随内部 RPC 协议；这是内部耦合，不是给第三方进程的稳定公开 API。

## 2. 现场核对的 DSH 能力（0.3.0-rc.4）

`cordis_inspect` 的 Host Service 目录显示，当前 DSH Desktop Host 中实际存在以下可用于本方案的服务：

| DSH Host 服务 | 对方案的意义 |
|---|---|
| `llm`（`stream`、`listProviders`、`prepareCall` 等）+ `agentDefaultModel` | worker 可直接调用当前 DSH 已配置模型/路由做一次图片分类调用，无需复制 API key，也不必创建对话 Session |
| `attachments`（读取/保存图片附件） | 可以把 job 中的图片作为 `image` 内容块送给支持视觉的模型 |
| `agentLoop` / `agents` / `sessionController` | 如需要，也可创建/恢复独立 Agent Session 处理复杂任务；但固定标签分类没必要走完整 agent loop |
| `webServer.register`、`webApp.getAdvertisedUrl` | 可注册 loopback HTTP 路由（push/通知方案的基础）；端口每次可能不同，Web GUI 也带登录认证 |
| Host 插件/bundle 机制（`apply(ctx, config)`，`ctx.effect`/`ctx.on`） | 可把一个长期运行的 Host-only worker 插件装到 DSH 当前 profile；无需浏览器端 UI 插件 |
| Python SDK / `dsh` CLI | 官方 SDK 会懒启动**自己的** `dsh --profile sdk-minimal`、独立 `dsh_home` 与模型凭据；不会自动附加到当前 Desktop Session（见 DSH `python-sdk` 文档） |

DSH 的 Web GUI 不是在公开的“外部程序控制 API”文档下；当前 `sessionController.prompt` 等标注为 Remote 方法，主要供 DSH Web 客户端使用，带登录 cookie/启动 token 与 Remote 协议。**不应让 PicViewer 读取浏览器 cookie / startup token / 抓本地端口去模仿 Web 客户端**——版本升级、端口变化、登录轮换都会坏，且有安全暴露面。

## 3. 三种路径对比

| 维度 | A. PicViewer → DSH 自定义 HTTP 路由（push） | B. DSH Host 插件消费 outbox（pull）**（推荐）** | C. PicViewer 启动独立 DSH CLI / Python SDK |
|---|---|---|---|
| 谁发起模型任务 | PicViewer POST 给 DSH 插件 | DSH 插件轮询/监听 outbox 后主动处理 | PicViewer 子进程启动 DSH runtime |
| 新增核心组件 | DSH Host 插件 + 自定义 loopback HTTP 路由 + PicViewer HTTP 客户端 | 一个 DSH Host 插件 worker | PicViewer 内启动/管理 DSH 进程、profile、凭据 |
| DSH 是否需运行 | 是 | 是（未运行时任务排队） | 每次/常驻自己启动 DSH（不是当前 Desktop） |
| 使用当前 DSH 模型登录 | 能（插件内 `ctx.llm`） | 能（插件内 `ctx.llm`） | **不能自动复用**：SDK 要独立 `dsh_home` + provider 凭据配置；只是“另一套 DSH” |
| 入站认证/端口问题 | 要设计 loopback+secret 防 CSRF/本地滥用；要发现动态端口 | 无入站网络面；读同一个 StoreRoot 目录即可 | 无网络；有进程/凭据管理面 |
| 离线/重启恢复 | 请求失败需自己回退队列/重试 | 原生 durable（队列/台账已持久化）；两端任一稍后启动都能继续 | 每次启动开销大、与 Desktop 状态脱节 |
| 延迟 | 最好：入队/唤醒立即，结果仍可异步 | 轮询约 1–2 秒 + 模型时间；体感仍自动 | 冷启动 + 模型时间，最慢 |
| 实现风险/维护面 | 中：新 HTTP route、认证、版本协议 | **低到中**：只写一个 Host 插件 + 复用现有协议；DSH 内部 `llm`/attachment API 仍需随 DSH 版本校验 | 高：打包/路径/凭据/版本重 |
| 适合场景 | 想做成其它软件也能调用的常驻本地 AI 服务 | 个人桌面、当前 DSH + 喵喵图库联动 | 要求完全不依赖 DSH Desktop 进程常开 |

**推荐 B。** A 可以作为以后上层优化（快速唤醒/在线检测），而不是第一版唯一通路。C 只在“必须由 PicViewer 独立运行、完全不依赖 DSH 桌面开着”时才考虑；届时更现实的是单独配置一个本地模型/官方 API provider，而不是复用当前 DSH Desktop 登录。

## 4. 推荐架构（B）具体形态

```text
喵喵图库（已有）                                  DSH Desktop（新增 Host-only 插件 worker）
──────────────────────────────                  ─────────────────────────────────────────────
右键“更新 AI 标签”/批量/自动导入
        │
        ▼
AiTagQueueService.EnqueueAsync
  SQLite ai_tag_runs = queued
  outbox/<runId>.json  ──────────────轮询/监听──────────► 读 job（types + images）
                                                          │
                                                          ├─ 取图片（优先小尺寸预览）
                                                          ├─ ctx.llm.stream（当前视觉模型）
                                                          ├─ 解析/自检 schema/keys/confidence
                                                          ▼
   polls inbox/<runId>.json ◄──────原子写回────────────── inbox/<runId>.json
        │
        ├─ 校验 runId/libraryVersion/type/value/imageId 是否属于任务
        ├─ 跳过 manual Override；AI 写回非人工类型
        ├─ SQLite 事务：image_tag_assignments + run=applied
        └─ processed/<runId>/ 归档；非法结果 failed/<runId>/ + error.txt
```

### 4.1 DSH worker 的任务处理

- 插件是一个 Host-only bundle（无浏览器 UI），`apply(ctx, config)` 中启动一个受 `ctx.effect` 管理的轮询循环/文件监视；轮询 `StoreRoot\ai-bridge\outbox\*.json`（建议 1–2 秒轮询；文件监视在 OneDrive/网络盘不可靠，可作为加速信号）。可配置要监听的 StoreRoot 列表；当前个人环境就是一个路径。
- 读到 `queued` 对应 job 后：
  - 读取 `types`（key/name/values/isNone）和 `images[].path`、`existingTags`；
  - 优先读小尺寸 JPEG/PNG 预览（见 §5 的格式/成本优化）；
  - 用 DSH `ctx.llm.stream` 当前默认的**支持 image 输入的模型**；`agentDefaultModel.currentSelection()`/`provider`+`model` 选择；按 job 的 `types` 作为封闭候选集合，要求输出严格 JSON（每类型一个 value key + confidence，未知类型/值不允许）；
  - 按 job 的 `imageId` 生成 `TaggingResultDocument`：`schemaVersion:1`, `runId`, `libraryVersion`, `items[]`；只输出当前 job 的图片，不创造 key；
  - 原子写到 `inbox/<runId>.json`（临时文件 + rename）。
- **不要**让 worker 直接写 SQLite 或改原图：写回仍由喵喵图库负责，这样人工 Override/事务/未知值拒绝/审计只有一套实现。worker 可以读 `existingTags` 中 `source=manual` 的类型并跳过请求（省 token），但即使它给出这些类型，PicViewer 也会跳过并计入 `skippedManual`。
- worker 并发：单 worker 串行或最多 1–2 个并发；同一 run 不重入；多图 job 内逐图调用，每图拿到严格结构后汇总；对网络/模型瞬时错误有限重试；不要对无效 JSON/未知结构无限重试。

### 4.2 为什么不直接注入当前聊天 Session

DSH 当前会话确实有 `sessionController.prompt`、`wait`、`observeEvent`、`state` 等 Remote 能力，也有 cross-session 的 `session_send_message` 工具；但：

1. 当前 Session 是交互式、长期共享的对话；后台图片任务会与用户消息抢占、混入 reasoning/tool 历史，结果不是稳定接口。
2. 它可能正在等用户审批/输入或被暂停；右键任务没有可靠完成时间，且会消耗当前对话上下文。
3. 外部 WPF 要调用 Remote 方法需要 owner 凭证与内部 carrier；直接复用网页 token 不适合作为应用间集成。
4. 当前 Agent 的对话历史/提示与“固定标签库 + 严格 JSON 输出”任务不同；为标签分类新建专用的一次性 `ctx.llm.stream` 调用更可控、更便宜，也不会让每张图片污染对话。

如果以后确实需要 Agent 做更复杂判断（多图/多轮推理），可以由 worker 插件在内部创建一个**专用 session/preset** 或调用 Agent loop，但那是实现细节；请求调度/结果交付仍应走 outbox/inbox，而不是用户当前聊天 Session。

### 4.3 和“push HTTP 路由”的关系

如果必须要“点击时立刻知道 DSH 是否在线并返回接受确认”，可在同一个 Host 插件里再注册一个 loopback 路由：

- `GET /api/meow-gallery/health` → worker 在线、watchRoots、provider/model、版本；
- `POST /api/meow-gallery/poke` → 仅通知 worker 立即扫 outbox（不携带图片/模型请求），返回 202；
- 仅绑定 loopback，并要求本地共享 secret 或 owner 认证；不接受远程网卡；不把模型 API key 暴露给 PicViewer。

但这只是 UX 增强。即使有 push，结果仍宜异步写入 inbox；PicViewer 仍会是结果校验/写回的唯一权威。第一版可先做 B 的 heartbeat 文件，后续再加 route。

## 5. 推荐方案仍需补的几个小项（可行性边界）

1. **Worker 在线状态/心跳**
   - 新增 `ai-bridge/worker-dsh.json`（例如 `{worker:"dsh", version, pid, status:"idle|busy", watchRoots, model, updatedAt}`），DSH worker 每 2–5 秒更新；PicViewer 读心跳区分“DSH worker 在线处理中”和“DSH 未运行/未安装 worker”。
   - 设置窗口与 pending 提示建议改成：`等待 DSH 处理（worker 在线）` / `DSH worker 未启动，任务已排队`。否则用户仍会看到“一直等待”而不知道是 DSH 没开。
2. **错误通道**
   - 现有 inbox 结果没有合法错误状态：worker 若模型失败/无视觉模型/无权限，当前只能不写或写无效结果（会被 failed 但不带友好原因）。建议扩展 result 可选字段：`status:"error", error:"…", errorCode:"no-vision-model|provider-error|invalid-image|…"`；PicViewer 对 `queued` run 的 error 结果标记 `failed`，保留错误消息并归档 failed，不发“一直等”。
3. **图片格式/尺寸/成本**
   - DSH `ImageMediaType` 支持 png/jpeg/webp/gif；喵喵图库允许 TIFF/BMP/HEIC（取决于 WIC 扩展）等。worker 不能假设任意原图都能直接作为模型 vision 输入。
   - 可行做法：PicViewer 入队 job 时增加 `previewPath`（由现有缩略图/预览服务生成的小尺寸 JPEG/PNG，存在 StoreRoot 缓存），worker 只做加载；也便于控制 token 成本与速度。小图（512–1024 px 长边）足够判断“内容/人物特写”标签。不要上传原图到模型（更大、更慢、更贵）。
4. **模型/隐私/费用说明**
   - DSH worker 用的是当前 DSH 的 provider/model；如果它是云端 API，图片会发给该 provider。自动开关打开时应当有明确提示；默认关；或只在右键/批量显式操作时调用。当前 DSH 默认模型未必支持图像 input，worker 应检查 `inputModalities` 中包含 `image`，没有则报 `no-vision-model`，或在 DSH 设置中选一个支持视觉的模型。
5. **DSH 生命周期**
   - Host 插件随 DSH Desktop 激活，DSH 关闭 worker 就停；任务留在 outbox；DSH 重新打开后插件必须能自动恢复轮询。安装/启用/卸载插件需要通过 DSH 的 plugin manager（bundle）进行，属于修改当前 profile 的操作；需用户明确授权。
6. **运行在 DSH 侧的插件权限**
   - Host 插件是 Node/Electron 侧代码，拥有 `fs`/`ctx.llm` 权限，读取 job 路径和写 inbox 即可；不需要给 PicViewer DSH 登录凭据，也不需要 DSH 暴露到非 loopback 网络。插件只接受配置的 StoreRoot，不任意读取其他路径。
7. **现有协议兼容**
   - PicViewer 现有 outbox JSON（`schemaVersion/kind/runId/reason/libraryVersion/types/images/instructions`）和 inbox result（`runId/libraryVersion/items`）已经够用；新增 `previewPath`、`status/error`、heartbeat 都是**可选向后兼容扩展**，旧离线 `--export-tag-job`/`--apply-tags` 不受影响。

## 6. 分阶段落地建议

**阶段 A（推荐先做，最小闭环）**
1. 做一个 DSH Host-only bundle `meow-gallery-ai-worker`：
   - 配置 watchRoot（当前喵喵图库 StoreRoot）；
   - 轮询 outbox；读取 job；用 `ctx.llm.stream` + 当前 vision 模型的严格 JSON 输出结果；写 inbox；
   - 写 worker heartbeat；失败写入 error result。
2. 喵喵图库小改：
   - `AiTagQueueService` 读取 worker heartbeat，UI 显示在线/离线；
   - 识别 error result 为 failed（保留错误文本），不再无限等；
   - 可选：入队时附加 `previewPath` 小图。
3. 验收：右键单张 → worker 自动处理 → inbox → `applied` / manual skipped；关闭 DSH 后队列等待且 UI 明确显示离线；重开 DSH 自动恢复；批量/自动导入同一条路径。

**阶段 B（可选）**
- 加 loopback health/poke 路由，右键可获得 DSH 在线检测、立即唤醒；
- 如果希望更深入图片理解，可在 worker 内按需升级为专用非交互 Session；但标签分类仍优先直接 `ctx.llm.stream`，不要复用用户当前 Session。

**阶段 C（只有需要脱离 DSH Desktop 时）**
- PicViewer 自己启动官方 DSH CLI/Python SDK（独立 `dsh_home`、provider 凭据）或直接接入视觉 API；这是另一套模型接入，不等同于“连接当前 DSH”。

## 6.5 从标签结果准确性看：A（DSH Host 插件）与 C（独立 DSH CLI/SDK）有差别吗？

**结论：传输/宿主架构不会天然让某一个更准；语义准确率由模型、提示词/标签口径、输入图片质量和结果校验决定。若两边用相同的视觉模型、相同的 rubric、相同的图片输入与输出约束，A 与 C 的准确率应在同一水平，差异主要是采样噪声与实现细节。**

实际会把两者拉开差距的点：

1. **模型是否相同、是否支持 image input（最大变量）**
   - A 在 DSH Desktop 内可直接用 `agentDefaultModel.currentSelection()`/已配置的 provider 路由，并检查模型的 `inputModalities`。但如果用户把默认模型切成了纯文本或低质量模型，A 也会准确率差/失败；应允许 worker 配置固定 vision 模型。
   - C 的官方示例是 `sdk-minimal`、默认 `deepseek-v4-flash` 一类模型，需自己提供 provider 凭据并显式配置模型；如果忘了换 vision 模型或用了较弱模型，准确率会低于 A。反过来，如果 C 专门配置了更强的视觉模型，C 也会更准。**应把两边固定到同一个最强视觉模型再比较。**
2. **prompt / 标签口径（比架构影响大得多）**
   - 两个方案都应把 `types.values` 作为封闭候选集，并给每个值写清定义/边界与示例（尤其“无”“无明显特写”“足部/手部/胸部”的判定标准）。单靠 4–5 个标签名让模型自由发挥，两者都会在边界样本上不稳定。
   - A 的插件可以直接拼严格的 system+user prompt、要求只输出 JSON，并加“低置信度给 confidence/留空”等规则。C 的 `sdk-minimal` 默认 system prompt 是通用软件工程助手，还需对齐 prompt；否则通用 coding-agent 的“解释/工具调用/长输出”倾向会让结果格式更不稳定（这不是语义能力差异，但会增加解析失败/重试）。
3. **图片输入（对特写标签尤其重要）**
   - 若 A 为了省 token 只发很小缩略图，而 C 的 `read_image` 能看到更高分辨率，A 在足部/手部/胸部等细节上可能更差；反过来若 C 的附件预处理压缩更狠，也会差。
   - 建议两边都用**同一张、同一尺寸上限的输入**（如长边 1024–1536 px 的 JPEG/PNG；先做一组 512/1024/1536 的对比），或者给 A 增加“低置信度时裁剪再问一次”的流程。C 的 Agent 可能能用 shell 裁剪/放大辅助，A 插件同样可以实现同样的多步流程，所以这不是架构不可弥补的差距。
4. **一步分类 vs Agent 多步**
   - A 推荐 `ctx.llm.stream` 直接视觉分类：上下文干净、每次调用确定性高、成本低，适合固定标签库。
   - C 若跑 `sdk-minimal` 的 Agent，多轮思考/`read_image`/可能的裁剪脚本也许在少数难图上有帮助，但增加了工具调用失败、跑偏、上下文污染和延迟的方差；多数样本不会因此显著提升。需要多步审慎判断时，可以把它做成固定两阶段 pipeline（内容→人物→裁剪验证），两边都可复用。
5. **temperature/随机性、重试与校验**
   - 两者都应固定 temperature（如 0 或低值）、同一模型版本、同一输入；用 PicViewer 的 `ToSuggestions`/key 校验把不合格输出挡在写回前。可对低置信度或格式失败做一次有界重试。
6. **哪边更容易把配置做对**
   - A 直接复用当前 DSH Desktop 已登录的模型/provider 与 attachment 管道，不需要复制凭据；更容易保证“用的就是用户当前选的视觉模型”，但 DSH 桌面会话/升级可能改变默认模型，需要 worker 里固定选择或配置。
   - C 独立 runtime 可版本锁定、可重复，但需要自己配 `dsh_home`、provider/model/API key；未认真配置时很容易用到能力弱或不支持图片的默认模型，实际准确率更差。

**建议的准确率验证方法**：挑 30–50 张覆盖“照片/动画/截图/无”与“足部/手部/胸部/无明显特写/无”的人工金标准图片（可双人复核），用同一 vision 模型、同一 prompt、同一输入尺寸，两边各跑一次；统计每个类型的准确率/混淆矩阵/人工覆盖保留率/非法输出率。再决定是否值得上 C；通常应先针对混淆类改 rubric/裁剪，而不是换宿主。

## 7. 需要的用户决策

1. 是否同意**首选 B（DSH Host-only 插件主动消费 outbox 并写回 inbox）**，而不是把请求注入当前聊天 Session？
2. 是否同意安装/启用一个本地 DSH Host-only 插件 bundle（会修改当前 DSH profile 的插件配置）？
3. Worker 使用 DSH 当前默认模型（需要它支持 image input），还是允许在插件配置里指定 provider/model？
4. 自动导入开关打开时，是否允许 DSH worker 自动处理新增图片（意味着图片会发到 DSH 配置的模型 provider，可能产生费用）？还是自动/右键都先仅在 DSH worker 在线时执行？
5. 首版是否接受“文件轮询 + heartbeat”，先不做 HTTP 路由；以及是否把预览小图（`previewPath`）纳入 job 协议？

如果确认 1–5，下一步就是做 Host-only worker 插件，按阶段 A 把“右键 → DSH 判断 → inbox → SQLite 标签写回”跑通，再更新自动化/QA/文档。
