# 当前行为规范

本目录描述已实现行为，是后续开发的事实来源。需要改变行为时，先在 `openspec/changes/<change-id>/` 写 delta spec，完成后再合并到这里的对应 capability。

| capability | 文档 |
|---|---|
| 图库、扫描、来源与删除 | [library-management/spec.md](library-management/spec.md) |
| SQLite 存储、备份、恢复与迁移 | [storage-recovery/spec.md](storage-recovery/spec.md) |
| 主界面、浏览、预览与元数据 | [browsing-metadata/spec.md](browsing-metadata/spec.md) |
| 类型化标签系统与标签库 | [tag-system/spec.md](tag-system/spec.md) |
| 内置标签库 builtin-v6 | [builtin-taxonomy/spec.md](builtin-taxonomy/spec.md) |
| 套图识别 | [album-discovery/spec.md](album-discovery/spec.md) |
| AI 自动标签与 DSH CLI 队列 | [ai-tagging/spec.md](ai-tagging/spec.md) |

项目约定、格式与流程见 [../project.md](../project.md)。
