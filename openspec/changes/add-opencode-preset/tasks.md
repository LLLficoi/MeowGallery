# 实施与验证清单

## 1. 预设与界面

- [x] 在 `AiConnectionProfile` / `AiEndpoint` 增加 OpenCode 预设与根地址常量。
- [x] 在模型连接编辑页增加「填入 OpenCode 预设」按钮，复用预设填充逻辑且不覆盖用户自定义名称。

## 2. 测试与验证

- [x] 核心测试覆盖 OpenCode 预设字段、配置校验与规范化。
- [x] 运行 `dotnet build src/PicViewer/PicViewer.csproj -c Release` 与核心测试。
- [ ] 使用真实 OpenCode API Key 与合成图/单张图片验证请求和结果（需用户授权凭据）。
