# 内置标签库快照

`builtin-v4.json` 是从 `builtin-v4` 内置种子导出的纯标签定义快照（12 个类型、202 个值），不包含任何图片、图片路径、用户标签分配或 AI 运行记录。

- 版本：`builtin-v4`
- 来源：`src/PicViewer.Core/Models/TagModels.cs`
- 格式：应用标签库编辑器的 JSON 导入/导出格式（`version` / `types` / `values`，含 `multiSelect`、`nameEn`、`isNone`、`description`）
- 用途：在“存储、启动与 AI 设置 → 编辑标签库…”中选择“导入 JSON…”；也可作为只读参考。

图像数据、缩略图缓存、图库数据库 `library.sqlite` 和打包产物 `dist/` 都不在仓库中；详见仓库根目录的 `.gitignore`。
