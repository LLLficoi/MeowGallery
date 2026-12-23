# 来源平台优先查找 Bilibili 与小红书

## 背景

当前内置来源平台提示词只优先列出 微博、X、Pixiv，实际日常图源中 Bilibili 与小红书也占很大比例。用户希望把 Bilibili、小红书加入来源平台配置，并在识图来源检索时优先查找这两个平台。

## 范围

- `builtin-v7`：`source_platform` 的内置说明改为优先使用 `Bilibili`、`小红书`、`微博`、`X`、`Pixiv`，并明确检索时优先查找 Bilibili 与小红书。
- 内置 DeepSeek 研究 prompt 与 DSH prompt：请求包含 `source_platform` / `source_url` 时，优先搜索 Bilibili 与小红书，再搜索微博、X、Pixiv 等；来源平台仍只能在有可靠证据时输出。
- 保留 X、Pixiv 的原帖逐图核验规则以及离线注入保护；Bilibili、小红书链接仍按未核实候选处理，不新增网络核验接口。
- 同步更新内置标签库版本、快照、测试与 OpenSpec 主规范。

## 非目标

- 不新增 Bilibili 或小红书原帖自动抓取/逐图核验接口。
- 不改变人工 Override、离线导入、官方 CG 套图以及现有 X/Pixiv 核验语义。
- 不把 Bilibili、小红书作为唯一来源；其他平台仍可在有证据时输出。
