# 喵喵图库 · Meow Gallery

本地优先的 Windows 桌面图库。用 SQLite 索引和标签系统整理本地图片，原图保持只读。

## 基本功能

- **图库**：添加文件夹或单张图片、来源筛选、拖入导入、F5 增量重扫、离线来源重新定位。
- **浏览**：缩略图网格 / 列表、大图预览、自然名称 / 修改日期排序、键盘导航。
- **相册集**：在图库与相册集间切换，按当前排序批量手建、追加、改名、调序、解散与人工设封；支持识别同场人像与 Cos、同构图插画差分、同一游戏的截图、CG 和壁纸，以及同作品漫画。游戏图片可混合归组，无需官方来源。有交集的候选合并审阅。新图先匹配已有相册集，确认后只追加通过的图片。
- **元数据**：拍摄时间、相机 / 镜头 / ISO、GPS / 海拔、来源相册等；仅点击时打开 OpenStreetMap。
- **索引与存储**：SQLite WAL 索引、缩略图磁盘缓存与内存 LRU、修订备份与损坏恢复、可迁移数据区。
- **原图只读**：不改写原图或 EXIF；从图库移除只删索引和缓存引用，不删除原文件。
- **标签**：类型化标签库，支持单选 / 多选、中英双语显示名、内置 / 自定义、JSON 导入导出、人工 Override、筛选与过期机制。
- **开放式标签**：`ip` 作品 IP（官方名与常见简称）、`character` 角色、`coser` Coser、`source_platform` 来源平台、`source_url` 原帖链接、`official_cg_url` 官方 CG 套图链接。值由 AI 根据图片研究生成，可人工添加、筛选，链接可点击。
- **内置标签库**：`builtin-v9`，18 个类型、208 个值；完整定义见 [tag-library/builtin-v9.json](tag-library/builtin-v9.json)。
- **AI 标签**：支持本机 DSH CLI，以及可选的 DeepSeek API 研究型 worker（`deepseek_web_search` 图片搜索 / 深度思考、`deepseek_read_url`；需 API Key）；支持单张、批量与导入时自动；人工 Override 不被覆盖。
- **运行环境**：Windows 10/11 x64、.NET 10 WPF；支持 JPG/PNG/BMP/GIF/TIFF/WEBP/HEIC/AVIF/JXR（实际解码取决于系统 WIC 编解码器）。

## 技术栈

C# · .NET 10 · WPF · SQLite（Windows 自带 `winsqlite3.dll`）· x64

## 项目结构

```text
src/PicViewer/         WPF 客户端与界面
src/PicViewer.Core/    索引、元数据、标签、AI 队列与存储
tests/                 核心自动化测试与测试夹具
docs/                  设计、迭代与验收记录
tag-library/           builtin-v9 标签库 JSON 快照
samples/demo-gallery/  合成演示图库（非用户图片）
scripts/               构建发布、演示图库生成脚本
```

## 开发

迭代记录与开发流程见 [docs/development.md](docs/development.md)，当前行为规范见 [openspec/project.md](openspec/project.md)。

## 构建与测试

```powershell
dotnet build src/PicViewer/PicViewer.csproj -c Release
dotnet run --project tests/PicViewer.Core.Tests/PicViewer.Core.Tests.csproj -c Release
```

## 仓库范围

- 代码、测试、文档、合成演示素材和标签库定义在仓库内。
- `dist/`、打包产物、运行时 `Data/`、SQLite 数据库与备份、缩略图缓存、真实图库图片和本地日志不在仓库内，规则见 [.gitignore](.gitignore)。
