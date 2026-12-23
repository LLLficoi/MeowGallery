## RENAMED Requirements

- FROM: ### Requirement: Current built-in-v7 inventory
- TO: ### Requirement: Current built-in-v8 inventory

- FROM: ### Requirement: builtin-v7 open research guidance
- TO: ### Requirement: builtin-v8 open research guidance

## MODIFIED Requirements

### Requirement: Current built-in-v8 inventory
The built-in default library MUST be version `builtin-v8`. It MUST contain exactly 18 types and 209 values including 12 closed types with 203 values and six open multi-select types, each containing only its `none` sentinel.

| key | 中文 / English | mode | positive + none |
|---|---|---|---:|
| `content` | 内容 / Content | single | 11 + 1 |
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

#### Scenario: Fresh library uses builtin-v8
- **WHEN** a user creates a new library
- **THEN** its tag library version is `builtin-v8`
- **AND** it has 12 closed types (203 values) and six open types with only their none value
- **AND** all six open types are multi-select
- **AND** total type count is 18 and total value count is 209

#### Scenario: Open types have no fixed vocabulary
- **WHEN** the old built-in closed vocabularies are inspected
- **THEN** no IP/character/coser/source values are pre-seeded outside the single none sentinel of each open type

### Requirement: builtin-v8 open research guidance
The built-in open descriptions MUST instruct the model: identify IP names from reliable visible evidence and, when known, emit the official name and common abbreviation as separate values (e.g. `Neon Genesis Evangelion`, `EVA`); identify characters, and for cosplay emit the cosplayed character while optionally identifying the coser as a separate `coser` value; prefer canonical short names `微博`, `X`, `Pixiv`, `Bilibili`, `小红书` for `source_platform`, search those five platforms first, and still allow other platforms with a short common name when the image originates elsewhere; write only direct original-post URLs for `source_url`; search the web when necessary and return none rather than guess or fabricate. Both URL fields MUST require absolute HTTP(S) URLs. `official_cg_url` MUST identify the specific official set release and be absent or none if a set cannot be established.

#### Scenario: Unknown IP
- **WHEN** an image contains no recognizable IP evidence
- **THEN** the model returns only the `ip` none value instead of guessing

#### Scenario: Alias example
- **WHEN** the model reliably identifies Neon Genesis Evangelion and knows its common abbreviation
- **THEN** `ip` may carry `Neon Genesis Evangelion` and `EVA` as two values for the same image

#### Scenario: Other source platforms remain eligible
- **WHEN** a verified original post or visible evidence comes from a platform outside the five preferred names
- **THEN** `source_platform` may use a short common name for that platform instead of forcing one of the five preferred names

### Requirement: Pristine automatic upgrades
When a library's version and complete definitions exactly match a shipped pristine version (`builtin-v1`, `builtin-v2`, `builtin-v3`, `builtin-v4`, `builtin-v5`, `builtin-v6` or `builtin-v7`), initialization MUST automatically apply `builtin-v8`. Any custom/edited library MUST NOT be auto-overwritten. Types whose definitions did not change MUST keep their definition hashes and active labels; changed/removed definitions follow tag expiry/cascade rules.
`tag-library/builtin-v8.json` MUST be a definition-only export of the current seed (`isOpen` included for open types), without images/assignments/runs. `tag-library/builtin-v7.json` and `tag-library/builtin-v6.json` may remain as historical snapshots.

#### Scenario: Upgrade a pristine builtin-v4 library
- **WHEN** the app opens a library with `builtin-v4` exactly matching the shipped v4 seed
- **THEN** it becomes `builtin-v8`
- **AND** all 12 old types, 202 values and their active closed assignments remain valid without re-AI
- **AND** the six new open types exist with none only and no old open assignments

#### Scenario: Upgrade a pristine builtin-v5 library
- **WHEN** the library matches the shipped v5 definitions
- **THEN** it gains `game_screenshot`, `official_cg_url` and builtin-v8 provenance guidance
- **AND** existing content and unchanged source assignments remain valid while changed `source_platform` definitions follow expiry rules

#### Scenario: Upgrade a pristine builtin-v6 library
- **WHEN** the library matches the shipped v6 definitions
- **THEN** it becomes `builtin-v8` with `source_platform` guidance preferring `微博`, `X`, `Pixiv`, `Bilibili`, `小红书` while allowing other platforms
- **AND** unchanged types keep their active labels while changed `source_platform` definitions follow existing expiry rules

#### Scenario: Upgrade a pristine builtin-v7 library
- **WHEN** the library matches the shipped v7 definitions
- **THEN** it becomes `builtin-v8` with the corrected equal-priority source platform guidance
- **AND** unchanged types keep their active labels while changed `source_platform` definitions follow existing expiry rules

#### Scenario: Customized library is left alone
- **WHEN** a library has a legacy version but any definition was edited
- **THEN** initialization does not apply the built-in seed automatically
