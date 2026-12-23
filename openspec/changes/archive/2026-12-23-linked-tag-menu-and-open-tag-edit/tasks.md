# 实施与验证清单

## 1. 关联链接标签右键菜单

- [x] 在标签详情与已应用标签摘要中为链接型开放标签附加右键菜单（仅 `IsLink` 时显示）。
- [x] 菜单提供“复制标签路径”（复制链接文本）与“打开链接”（复用 `ExternalActions.TryOpenUrl`）。
- [x] 复制失败时给出可读提示。

## 2. 开放式标签左键文本编辑

- [x] `TagOptionViewModel` 增加内联编辑状态与编辑文本绑定。
- [x] 左键点击开放标签的正向值进入文本编辑模式，不再切换清零；点击“无”、`+ 添加` 保持原有语义。
- [x] 保存编辑后替换对应值并保留同类型其他值、整体成为人工 Override；支持取消与移除。
- [x] 更新工具提示与 `openspec/specs/tag-system/spec.md`。

## 3. 验证

- [x] 运行 `dotnet build src/PicViewer/PicViewer.csproj -c Release`（0 警告 0 错误）。
- [x] 运行 `dotnet run --project tests/PicViewer.Core.Tests/PicViewer.Core.Tests.csproj -c Release`（32 组通过；隔离 TEMP 下运行，避免工作区外临时目录权限限制）。
- [x] 记录验证结果并归档变更、更新 `docs/development.md` 迭代名称。
