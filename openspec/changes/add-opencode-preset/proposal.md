# 内置 OpenCode 模型连接预设

**状态为实现与验证中。** 在「设置 → 标签与 AI → 模型连接」中为内置 API harness 增加 OpenCode 预设：一键填入兼容 Chat Completions 的 OpenCode Go 根地址、画面识别适配器与 DeepSeek V4.1 Flash 1214 模型 ID，用户只需填写本机 API Key。

## 背景与问题

- 当前连接配置只提供「DeepSeek 研究预设」一项，使用 OpenCode Go 的用户需要手工查找并填写根地址、模型 ID 和适配器。
- OpenCode Go 提供 OpenAI 兼容的 Chat Completions 接口，并包含支持图片输入的 `deepseek-v4.1-flash`（DeepSeek V4.1 Flash 1214）；该接口并非 DeepSeek 原生服务端搜索协议，因此应使用通用画面识别适配器，而不是联网研究适配器。

## 提案范围

1. 增加 `CreateOpenCodePreset()`：名称「OpenCode 画面识别」，适配器 `chat-vision`，模式 `visual`，API 根地址 `https://opencode.ai/inference/go/openai/v1`，模型 ID `deepseek-v4.1-flash`。
2. 模型连接编辑页增加「填入 OpenCode 预设」按钮，保留用户自定义连接名称；与 DeepSeek 预设一样只预填字段，不保存连接、不写入 Key。
3. 补充核心测试，校验预设法与配置校验通过。

## 非目标

不自动替用户创建或启用连接，不读取 `OPENCODE_API_KEY` 等环境变量作为自定义端点凭据后备，不承诺 OpenCode Go 提供 `deepseek_web_search` / `deepseek_read_url` 服务端工具。

## 验收主线

在模型连接页点击「填入 OpenCode 预设」后，表单填入 OpenCode Go 根地址、`deepseek-v4.1-flash` 与画面识别适配器；填入本机 Key 并保存后，内置 harness 向 `{根地址}/chat/completions` 发送派生 JPEG 请求。详见 [AI 行为变更](specs/ai-tagging/spec.md)。
