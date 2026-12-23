# 内置标签库快照

`builtin-v9.json` 是从当前 `builtin-v9` 内置种子导出的纯标签定义快照（18 个类型、208 个值，其中 6 个开放式类型只保留 `none`），不包含任何图片、图片路径、用户标签分配或 AI 运行记录。`builtin-v8.json`、`builtin-v7.json`、`builtin-v6.json`、`builtin-v5.json` 与 `builtin-v4.json` 保留为旧版历史快照。

- 版本：`builtin-v9`（旧快照：`builtin-v8`、`builtin-v7`、`builtin-v6`、`builtin-v5`、`builtin-v4`）
- 来源：`src/PicViewer.Core/Models/TagModels.cs`
- 格式：应用标签库编辑器的 JSON 导入/导出格式（`version` / `types` / `values`，含 `multiSelect`、`isOpen`、`nameEn`、`isNone`、`description`）
- 用途：在“存储、启动与 AI 设置 → 编辑标签库…”中选择“导入 JSON…”；也可作为只读参考。

图像数据、缩略图缓存、图库数据库 `library.sqlite` 和打包产物 `dist/` 都不在仓库中；详见仓库根目录的 `.gitignore`。
