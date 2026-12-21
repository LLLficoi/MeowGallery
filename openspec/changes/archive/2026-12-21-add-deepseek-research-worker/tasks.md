# Tasks — add-deepseek-research-worker

## 规格/设置

- [x] OpenSpec proposal/design/delta
- [x] AppSettings: DeepSeek API key/baseUrl/model/reasoning/timeout + `AiTaggingEngine="deepseek-api"`
- [x] AppViewModel worker selection、1 图/run（deepseek-api）、状态/重启逻辑
- [x] StorageSettingsWindow: worker 选择、API key PasswordBox、保存并重启按钮、说明/状态

## Worker

- [x] `DeepSeekApiTagWorker : IAiTaggingWorker`
  - [x] key 解析（settings 或 DEEPSEEK_API_KEY）与 DisplayStatus
  - [x] 本地有界 JPEG data URL（方向校正）
  - [x] per-image research prompt（图片/IP/角色/Coser/平台/原帖链接/服务端工具/严格 JSON）
  - [x] Chat Completions 请求：thinking enabled、reasoning_effort、deepseek_web_search + deepseek_read_url、stream=false
  - [x] finish_reason/choices/content/JSON 解析、runId/libraryVersion 校验、合并 items、WriteInboxResultAsync
  - [x] HTTP/超时/无效响应→failed，无部分写入，错误不泄露 key
- [x] queue poll/apply 复用现有路径

## 测试

- [x] mock handler：校验 request JSON/Authorization/图片 data URL/工具/thinking
- [x] mock 成功响应→inbox→queue→SQLite，封闭+开放写入，manual 跳过
- [x] HTTP 401、非 stop、无效 JSON、key 缺失状态测试
- [x] 更新测试注册；全部 Release tests 通过

## 文档/交付

- [x] 主 specs、`docs/development.md` 迭代 21、README/QA 文档
- [x] 真实 API 复测（需用户提供 DeepSeek API Key；不写入仓库）
- [x] 构建，打包（必要时用户关闭 app），提交并推送
