# Tasks — add-open-research-tags

## 规格与模型

- [x] `TagTypeDefinition`、JSON 配置 DTO、编辑器模型/校验/预览/哈希支持 `IsOpen`
- [x] `ImageOpenTagAssignment`、开放标签规范化/校验/URL 规则与类型级哈希
- [x] `builtin-v5`：5 个开放类型（IP/角色/Coser/来源平台/原帖链接），v1–v4 pristine 自动升级

## 存储与服务

- [x] schema v10：`is_open` 列 + `image_open_tags` 表/索引/迁移/DDL/seed
- [x] 读取、保存、删除、AI 事务回写开放式赋值；ApplyTagLibrary 级联/过期
- [x] 手工添加/移除/none/Toggle、Override 冻结、OpenTagAssignments 刷新
- [x] 筛选动态值/清除/投影/选中照片详情状态

## AI 与 UI

- [x] 任务 job 类型 `openEnded`、existingTags 开放标签、结果校验（自由文本 + URL + none 互斥/上限）
- [x] DSH prompt：开放研究规则、允许 web_search/web_fetch、IP 官方名/简称、角色/coser、来源平台/原帖链接、不确定 none
- [x] 右侧开放标签 chips、输入添加、链接打开；筛选动态；编辑器 IsOpen
- [x] 文档：README 基本功能、OpenSpec specs、docs/development 迭代 20、OpenSpec change 归档

## 验证

- [x] 核心测试：校验/哈希/编辑、手工 open、Override、过期/级联、AI result 接受/拒绝/atomic、v4→v5 迁移、schema9→10 保持旧标签；开放筛选由真实 WPF capture 验证
- [x] 核心 Release 测试全过（更新既有数量断言）
- [x] 真实 DSH CLI 至少验证一次联网研究输出（IP/角色/来源链接），应用到快照并检查 UI
- [x] 真实数据备份、应用迁移到 builtin-v5；打包、核验、提交并推送