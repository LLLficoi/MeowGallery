# Tasks

- [x] 将内置标签库升级为 `builtin-v7`，保留 `builtin-v6` 原始定义用于自动升级并更新 `source_platform` 描述。
- [x] 更新 DeepSeek 研究与 DSH 研究提示词：来源检索优先查找 Bilibili 与小红书，来源平台规范名称加入 Bilibili、小红书。
- [x] 生成 `tag-library/builtin-v7.json` 快照，更新测试与规范引用。
- [x] 运行 Release 构建与核心测试，确认全部通过。
- [x] 归档 change 并提交推送。

验证结果：Release 构建 0 警告 / 0 错误；核心测试 34 组全部通过（`docs/test-results.txt`）。
