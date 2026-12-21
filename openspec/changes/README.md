# OpenSpec Changes

这里存放尚未合并的行为变更提案。`archive/` 存放已完成的提案；归档后的 delta 已合入 `../specs/`。

新建一个 change 时创建 `openspec/changes/<change-id>/`：

```text
<change-id>/
├── proposal.md                    # 背景、目标、范围、非目标
├── design.md                      # 可选：技术方案与取舍
├── tasks.md                       # - [ ] 任务清单与验证项
└── specs/<capability>/spec.md     # ## ADDED / MODIFIED / REMOVED Requirements
```

delta spec 中的每条 `### Requirement:` 至少包含一个 `#### Scenario:`；Scenario 使用 `**WHEN**` / `**THEN**` / `**AND**`。修改或移除既有需求时必须写出完整的 Requirement 名与变更后/移除前内容。

完成后把变更合入 `../specs/` 对应 capability，并将整个 change 目录移入 `archive/YYYY-MM-DD-<change-id>/`。不要删除 `archive/` 里的历史。README 不记录开发迭代；迭代名称只更新在 [docs/development.md](../../docs/development.md)。
