## MODIFIED Requirements

### Requirement: Current built-in-v7 inventory
The built-in default library MUST be version `builtin-v9`. It MUST contain exactly 18 types and 208 values including 12 closed types with 202 values and six open multi-select types, each containing only its `none` sentinel.

| key | 中文 / English | mode | positive + none |
|---|---|---|---:|
| `content` | 内容 / Content | single | 10 + 1 |
| `closeup` | 人物特写 / Close-up | multi | 9 + 1 |
| `foot_decor` | 足部装饰 / Footwear & hosiery | multi | 17 + 1 |
| `rating` | 内容分级 / Rating | single | 3 + 1 |
| `outfit` | 服装 / Outfit | multi | 28 + 1 |
| `accessories` | 配饰 / Accessories | multi | 17 + 1 |
| `character_features` | 角色特征 / Character features | multi | 9 + 1 |
| `pose_action` | 姿势与动作 / Pose & action | multi | 23 + 1 |
| `props` | 道具 / Props | multi | 14 + 1 |
| `scene` | 场景元素 / Scene elements | multi | 21 + 1 |
| `theme` | 主题与世界观 / Theme & setting | multi | 17 + 1 |
| `adult_elements` | 成人元素 / Adult elements | multi | 22 + 1 |
| `ip` | 作品 IP / IP & franchise | open multi | none only |
| `character` | 角色 / Characters | open multi | none only |
| `coser` | Coser / Cosplayer | open multi | none only |
| `source_platform` | 来源平台 / Source platform | open multi | none only |
| `source_url` | 原帖链接 / Original link | open multi | none only |
| `official_cg_url` | 官方 CG 套图链接 / Official CG set URL | open multi | none only |

#### Scenario: Fresh library uses builtin-v9
- **WHEN** a user creates a new library
- **THEN** its tag library version is `builtin-v9`
- **AND** it has 12 closed types (202 values) and six open types with only their none value
- **AND** all six open types are multi-select
- **AND** total type count is 18 and total value count is 208

#### Scenario: Open types have no fixed vocabulary
- **WHEN** the old built-in closed vocabularies are inspected
- **THEN** no IP/character/coser/source values are pre-seeded outside the single none sentinel of each open type

### Requirement: Content and rating values
The single-select `content` type MUST keep: `photo`, `illustration`, `anime_frame`, `game`, `comic`, `sketch`, `render_3d`, `ui_screenshot`, `meme`, `text` plus `none=无法判断`. The single-select `rating` type MUST be 全年龄 `general` / 色图 `suggestive` / 黄图 `explicit` plus `none=无法判断`; its description MUST judge visible adult level without inferring character age and MUST NOT treat a cute/young-looking art style by itself as suggestive/explicit.

#### Scenario: Rating alternatives
- **WHEN** the model evaluates an image's rating
- **THEN** it chooses one of general/suggestive/explicit, or none when unable to judge/not applicable
- **AND** `none` is not a fourth adult tier

### Requirement: Pristine automatic upgrades
When a library's version and complete definitions exactly match a shipped pristine version (`builtin-v1`, `builtin-v2`, `builtin-v3`, `builtin-v4`, `builtin-v5`, `builtin-v6`, `builtin-v7` or `builtin-v8`), initialization MUST automatically apply `builtin-v9`. Any custom/edited library MUST NOT be auto-overwritten. Types whose definitions did not change MUST keep their definition hashes and active labels; changed/removed definitions follow tag expiry/cascade rules except for the built-in content migration below.
`tag-library/builtin-v9.json` MUST be a definition-only export of the current seed (`isOpen` included for open types), without images/assignments/runs. `tag-library/builtin-v8.json`, `tag-library/builtin-v7.json` and `tag-library/builtin-v6.json` may remain as historical snapshots.

#### Scenario: Upgrade a pristine builtin-v4 library
- **WHEN** the app opens a library with `builtin-v4` exactly matching the shipped v4 seed
- **THEN** it becomes `builtin-v9`
- **AND** all 12 old types, 202 values and their active closed assignments remain valid without re-AI
- **AND** the six new open types exist with none only and no old open assignments

#### Scenario: Upgrade a pristine builtin-v5 library
- **WHEN** the library matches the shipped v5 definitions
- **THEN** it gains `game`, `official_cg_url` and builtin-v9 provenance guidance
- **AND** existing content and unchanged source assignments remain valid while changed `source_platform` definitions follow expiry rules

#### Scenario: Upgrade a pristine builtin-v6 library
- **WHEN** the library matches the shipped v6 definitions
- **THEN** it becomes `builtin-v9` with `source_platform` guidance preferring `微博`, `X`, `Pixiv`, `Bilibili`, `小红书` while allowing other platforms
- **AND** unchanged types keep their active labels while changed `source_platform` definitions follow existing expiry rules

#### Scenario: Upgrade a pristine builtin-v7 library
- **WHEN** the library matches the shipped v7 definitions
- **THEN** it becomes `builtin-v9` with the corrected equal-priority source platform guidance
- **AND** unchanged types keep their active labels while changed `source_platform` definitions follow existing expiry rules

#### Scenario: Customized library is left alone
- **WHEN** a library has a legacy version but any definition was edited
- **THEN** initialization does not apply the built-in seed automatically

#### Scenario: Upgrade game labels
- **WHEN** a pristine library contains `game_cg` or `game_screenshot`
- **THEN** upgrade MUST map both to `game`, retaining manual overrides, AI sources, confidence and active status for previously valid content labels.

## RENAMED Requirements

- FROM: `### Requirement: Current built-in-v7 inventory`
- TO: `### Requirement: Current built-in inventory`
- FROM: `### Requirement: builtin-v8 open research guidance`
- TO: `### Requirement: Open research guidance`
