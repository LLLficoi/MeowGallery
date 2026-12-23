# Tasks

- [x] 将内置标签库升级为 `builtin-v8`，保留 `builtin-v7` 定义用于 pristine 自动升级。
- [x] 修正 `source_platform` 描述：微博、X、Pixiv、Bilibili、小红书五个名称并列优先，同时允许其他平台。
- [x] 修正 DeepSeek 研究与 DSH 提示词：优先搜索五个平台，但不限制只能来自这五个平台。
- [x] 生成 `tag-library/builtin-v8.json` 快照，更新测试与 OpenSpec 主规范。
- [x] 运行 Release 构建与核心测试，确认全部通过。
- [x] 归档 change 并提交推送。

验证结果：Release 构建 0 警告 / 0 错误；核心测试 34 组全部通过（`docs/test-results.txt`）。
