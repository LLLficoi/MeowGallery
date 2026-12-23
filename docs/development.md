# 开发文档

## 文档驱动的开发流程

当前行为以 [openspec/project.md](../openspec/project.md) 和 [openspec/specs/](../openspec/specs/) 为准；设计背景、历史细节与验收记录放在 `docs/` 作为参考。后续功能或行为改动先写 OpenSpec change，再实现，完成后归档并更新主规范。

1. 阅读 `openspec/project.md` 与相关 `openspec/specs/<capability>/spec.md`。
2. 新建 `openspec/changes/<change-id>/`：`proposal.md`（动机/范围/非目标）、`design.md`（必要时）、`tasks.md`（实施清单）、`specs/<capability>/spec.md`（`ADDED` / `MODIFIED` / `REMOVED` delta）。
3. 按 specs 实现并补测试；修改后在 `tasks.md` 勾选并记录验证结果。
4. 完成后把变更合并回 `openspec/specs/`，把 change 移入 `openspec/changes/archive/<YYYY-MM-DD>-<change-id>/`。
5. 只把源文件、测试、文档和标签库定义提交到仓库；`dist/`、运行数据 `Data/`、数据库/缓存、真实图片、本地路径和凭据永不提交。

## 迭代名称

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
20. 开放式研究标签（IP、角色、Coser、来源平台与原帖链接）
21. DeepSeek API 研究型 worker（图片搜索 + 深度思考 + 读链接）
22. 外部打开（原帖链接 / 在文件夹中显示 / 打开原图）的低权限诊断与兼容修复
23. 发布包继承的 Low Mandatory Label 清理（Explorer 直接启动也恢复 Medium Integrity）
24. 深度批量识别提速与按内容分类识别套图
25. 重叠套图归并与已有相册集增量审阅
26. 智能批量套图研究复用（类型预判、临时分组与代表图核实）
27. 关联链接标签右键菜单与开放式标签左键编辑
28. 人工 Override 保留 AI 源信息与恢复为 AI
29. 原帖逐图核验、候选隔离与历史链接筛查
30. 下载记录、元数据及水印本地溯源与按需原帖比对
31. 来源平台扩展：微博 / X / Pixiv / Bilibili / 小红书并行优先（builtin-v8）
32. 原帖核验阶段与 AI 结果失败诊断
33. AI 同图比对、高置信度原帖采纳与本地补查
34. 统一游戏分类与跨截图、CG、壁纸的同游戏套图识别（builtin-v9）
35. 带标题的 Pixiv 下载文件名识别与原帖补查
36. 五平台逐站搜索与多平台原帖合并

## 参考文档

- [当前行为规范](../openspec/specs/)
- [OpenSpec 项目约定与模板](../openspec/project.md)
- [架构说明](architecture.md)
- [标签系统设计](design/tag-system.md)
- [AI / DSH 集成设计](design/dsh-cli-integration.md)
- [验证记录](verification.md)
- [详细开发历史](development-history.md)
