# Meow Gallery Project Conventions

## 项目

喵喵图库（Meow Gallery）是本地优先的 Windows WPF 桌面图库：只读管理原图，用 SQLite 索引、缩略图缓存、类型化标签库和本机 DSH CLI 自动标签整理本地图片。

- 技术栈：C# / .NET 10 / WPF / SQLite（Windows `winsqlite3.dll`）/ x64。
- 主项目：`src/PicViewer/PicViewer.csproj`（程序集名 `MeowGallery`）；核心库：`src/PicViewer.Core/`；测试：`tests/PicViewer.Core.Tests/`。
- 当前基线：`SchemaVersion=15`（含相册集、待确认套图、AI 阶段记录、智能套图加速临时分组与人工 Override 背后的 AI 源信息保存/回退），内置标签库 `builtin-v6`（18 类型 / 209 值，12 个封闭类型和 6 个开放式类型），核心测试 33 组。

## 文档优先级

1. `openspec/specs/<capability>/spec.md`：**当前已实现行为的 source of truth**。
2. `openspec/changes/<change-id>/`：尚未合并的提案；实现前先写，归档后其 delta 合并进主规范。
3. `docs/design/*.md`、`docs/architecture.md`、`docs/verification.md`：设计背景、实现说明、历史验收，不覆盖主规范。
4. `README.md`：只保留项目简介、基本功能、技术栈、项目结构、开发入口和仓库范围；不写迭代过程、使用教程或示例截图。

## OpenSpec 目录与格式

```text
openspec/
├── project.md                  # 本文件：项目约定、流程、校验
├── specs/
│   └── <capability>/spec.md    # 当前行为规范
└── changes/
    ├── <change-id>/            # 进行中的提案
    │   ├── proposal.md
    │   ├── design.md           # 可选
    │   ├── tasks.md
    │   └── specs/<capability>/spec.md
    └── archive/                # 已归档提案
```

- capability 使用小写 kebab-case（如 `tag-system`、`ai-tagging`）。
- 每条需求使用 `### Requirement: <名称>`，至少包含一个 `#### Scenario: <名称>`。
- Scenario 用 `**WHEN**` / `**THEN**` / `**AND**` 描述可观察行为；关键词使用 RFC 2119 的 MUST / SHALL / SHOULD / MAY。
- change-id 使用 kebab-case，可带日期前缀；归档目录使用 `YYYY-MM-DD-<change-id>`。
- delta 文件使用 `## ADDED Requirements`、`## MODIFIED Requirements`、`## REMOVED Requirements`、`## RENAMED Requirements`。MODIFIED/REMOVED 必须引用已有需求名并保留完整上下文。
- 归档时把 delta 合入 `openspec/specs/` 对应 capability，保留不可变的归档历史。

## 开发流程

1. 读 `openspec/project.md` 与相关 `openspec/specs/**`。
2. 在 `openspec/changes/<change-id>/` 写 `proposal.md`（问题、范围、非目标）、`tasks.md`（可勾选清单）、必要时 `design.md`，以及 delta spec。
3. 按任务实现代码与测试；不改变规格之外的行为。若实现中需要改范围，先更新 delta spec。
4. 运行构建与测试（见下），更新 `tasks.md` 验证项。
5. 把变更同步回主 specs，将 change 移入 `archive/`，更新 `docs/development.md` 的迭代名称（只加名称）；`README.md` 不记录迭代过程。

本次是补建的 baseline：仓库此前没有 OpenSpec 文件或历史变更；`openspec/specs/` 是从既有实现、设计文档和验收记录整理出的当前事实，之后所有变更按上面的流程进行。

## 校验与常用命令

```powershell
dotnet build src/PicViewer/PicViewer.csproj -c Release
dotnet run --project tests/PicViewer.Core.Tests/PicViewer.Core.Tests.csproj -c Release
```

- 核心测试当前 32 组全部通过；`docs/test-results.txt` 存最近一次原始输出。
- 行为变化必须同时更新对应 spec 的 Requirement/Scenario。
- 发布包构建脚本为 `scripts/build-release.ps1`，其输出目录 `dist/` 不入库。

## 安全与仓库边界

- 不提交：`dist/`、打包产物、运行时 `Data/`、任何 `*.sqlite*` / `*.db*` / 锁 / WAL / 备份、缩略图或缓存、真实图库图片、模型凭据、token、`.env`、本地日志。
- `docs/screenshots/` 仅本地生成，可能含机器路径，已加入 `.gitignore`；README 与公开文档不使用示例截图。
- 仓库内保留的图片仅限 `samples/demo-gallery/`（脚本生成的合成演示图）与 `tests/fixtures/`（核心测试夹具）。
- 不提交个人绝对路径、用户名、图库来源目录或 Git 凭据；公开文档统一使用 `<repo>`、`%USERPROFILE%` 等占位符。
- 后续改动优先保持标签库数据可导出为 `tag-library/builtin-<version>.json`（只含定义，不含图片/用户分配）。
