# 实施与验证清单

## 1. 存储与模型

- [x] `SqliteCatalogStore.SchemaVersion` 升至 15；新增 `image_tag_ai_sources` / `image_open_tag_ai_sources` 及索引，v14→v15 迁移创建并回填现有 AI 分配。
- [x] 增加 AI 源信息的读取/替换/删除/按类型回退原子存储方法。
- [x] `LibraryService` 加载并维护 AI 源内存列表，提供 `HasStoredAiSource` 和 `RevertImageTagToAiAsync`。

## 2. AI 写回与人工 Override

- [x] `ResolveAiAssignments` 对人工 Override 类型继续解析合法 AI 建议，写入 AI 源信息，但不写入当前生效分配；保持 `SkippedManualCount` 与未知项计数语义。
- [x] `ApplyAiTagSuggestionsAsync` / `ApplyAiTagRunResultAsync` 持久化并更新 AI 源信息；仅 AI 源变化也提交新 revision 并备份。
- [x] 人工写入、开放标签编辑与过期清理保持 AI 源信息，过期清理同时清理过期 AI 源。

## 3. UI 与测试

- [x] `TagTypeViewModel`/标签详情显示“恢复为 AI”操作，调用 `AppViewModel.RevertPhotoTagToAiAsync` 并 Toast 反馈。
- [x] 新增核心测试组覆盖：封闭/开放标签人工 Override 保留并更新 AI 源、回退恢复 AI、无 AI 源回退清除人工、过期 AI 源不恢复、v14→v15 迁移回填。
- [x] 运行 `dotnet build src/PicViewer/PicViewer.csproj -c Release`（0 警告 0 错误）与核心测试（33 组通过），更新规范并归档。
