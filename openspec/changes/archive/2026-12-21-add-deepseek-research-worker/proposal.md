# Add Direct DeepSeek Research Worker

## 背景

当前 DSH CLI 的 `web_search` 是旧式 Messages 辅助搜索：请求只带文字 query、`web_search_20250305`、thinking 关闭，模型看不到原图。面对需要凭画面识别 IP/角色/Coser/来源的开放标签，它会退化成泛化文字搜索，往往搜到无关 AI 绘图站后返回 `none`；DSH 配置层也没有传图或开启深度搜索的开关。

DeepSeek 官方提供更适合的**服务端联网工具**：在带图片的消息中声明 `deepseek_web_search` 并开启 thinking，模型可在服务端按图搜索，并进行多步深度搜索（search / open_page / find_in_page，约 20 次工具调用）；同时可声明 `deepseek_read_url` 读取候选链接。该能力应直接接入 MeowGallery。

## 目标

- 新增 `DeepSeekApiTagWorker`（`IAiTaggingWorker`），通过 DeepSeek Chat Completions API 处理一个完整 AI 标签 run：
  - `deepseek-flash`、thinking enabled、默认 reasoning effort `high`；
  - 发送带原始图片（本地按需解码/校正方向/缩放成 JPEG data URL）与任务提示的 user 消息；
  - 声明服务端工具 `deepseek_web_search` + `deepseek_read_url`；
  - 把最终 JSON 按现有 `TaggingResultDocument` 校验/写入 inbox，复用队列、校验、manual Override、ledger 与备份。
- 新增 `AiTaggingEngine="deepseek-api"` 选择；现有 `dsh-cli` 保持可用并可一键切回。DeepSeek worker 用于整个 job 的所有标签（封闭 + 开放），不改变结果协议。
- 设置页支持选择 worker、填写/清除 DeepSeek API Key（也支持 `DEEPSEEK_API_KEY` 环境变量），显示可用状态。DeepSeek worker 下 UI 批次按 **1 图/run** 入队，给每张图完整的深度研究与工具预算。
- 错误、超时、API Key 缺失不泄露 key、不写部分结果；run 失败归档并保留现有 ledger。

## 非目标

- 不改 DSH 本身、不改 GitHub token/凭据逻辑、不上传真实图库数据到仓库。
- 不接入独立 Search/Fetch API（官方说明暂不支持图片搜索，且按次计费）；不登记新的搜索 SDK 依赖。
- 不删除现有 DSH CLI worker 或其 legacy 搜索能力；只新增可切换的 worker。
- 不默认对全部 585 张图自动重跑；由用户选择图片/AI 更新触发。

## 验收

- mock HTTP 测试验证请求含图片 data URL、`deepseek_web_search`、`deepseek_read_url`、thinking enabled、reasoning effort、API key 只进 Authorization；
- mock 成功响应经 worker→inbox→queue→SQLite 写入开放标签与封闭标签，manual Override 不覆盖；
- HTTP error、invalid JSON、无效结果被标 failed 且不写半份结果；无 key 时清晰提示；
- 真实 DeepSeek API 用用户提供的 key 对之前失败的机甲图复测，返回真正基于图片搜索/深度研究的 IP/角色结果（至少证明工具使用与响应解析链路）。
