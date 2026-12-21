# 喵喵图库 · Meow Gallery

本地优先的 Windows 桌面图库。用 SQLite 索引和标签系统整理本地图片，原图保持只读。

## 基本功能

- **图库**：添加文件夹或单张图片、来源筛选、拖入导入、F5 增量重扫、离线来源重新定位。
- **浏览**：缩略图网格 / 列表、大图预览、自然名称 / 修改日期排序、键盘导航。
- **元数据**：拍摄时间、相机 / 镜头 / ISO、GPS / 海拔、来源相册等；仅点击时打开 OpenStreetMap。
- **索引与存储**：SQLite WAL 索引、缩略图磁盘缓存与内存 LRU、修订备份与损坏恢复、可迁移数据区。
- **原图只读**：不改写原图或 EXIF；从图库移除只删索引和缓存引用，不删除原文件。
- **标签**：类型化标签库，支持单选 / 多选、中英双语显示名、内置 / 自定义、JSON 导入导出、人工 Override、筛选与过期机制。
- **内置标签库**：`builtin-v4`，12 个类型、202 个值；可导入的完整定义见 [tag-library/builtin-v4.json](tag-library/builtin-v4.json)。
- **AI 标签**：本机 DSH CLI 看图打标并回写；支持单张、批量与导入时自动；人工 Override 不被覆盖。
- **运行环境**：Windows 10/11 x64、.NET 10 WPF；支持 JPG/PNG/BMP/GIF/TIFF/WEBP/HEIC/AVIF/JXR（实际解码取决于系统 WIC 编解码器）。

## 技术栈

C# · .NET 10 · WPF · SQLite（Windows 自带 `winsqlite3.dll`）· x64

## 项目结构

```text
src/PicViewer/         WPF 客户端与界面
src/PicViewer.Core/    索引、元数据、标签、AI 队列与存储
tests/                 核心自动化测试与测试夹具
docs/                  设计、迭代与验收记录
tag-library/           builtin-v4 标签库 JSON 快照
samples/demo-gallery/  合成演示图库（非用户图片）
scripts/               构建发布、演示图库生成脚本
```

## 迭代

1. 需求拆解与技术选型
2. 核心层
3. 桌面界面与体验
4. 素材、测试、性能与发布
5. 品牌更名
6. 迭代需求与设计
7. SQLite 与可迁移数据区
8. 单文件导入
9. 右键移除图片与数据保护
10. 类型化标签库与 AI 回写接口
11. AI 自动标签与批量选择
12. 内置 DSH CLI 自动标签处理器
13. 自定义标签库
14. 结构化编辑器与过期机制
15. 双语标签显示
16. builtin-v2 标签库
17. 多选标签类型
18. builtin-v3 多选词表
19. builtin-v4 人物特写多选与足部装饰

## 构建与测试

```powershell
dotnet build src/PicViewer/PicViewer.csproj -c Release
dotnet run --project tests/PicViewer.Core.Tests/PicViewer.Core.Tests.csproj -c Release
```

## 仓库范围

- 代码、测试、文档、合成演示素材和标签库定义在仓库内。
- `dist/`、打包产物、运行时 `Data/`、SQLite 数据库与备份、缩略图缓存、真实图库图片和本地日志不在仓库内，规则见 [.gitignore](.gitignore)。
