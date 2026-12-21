## RENAMED Requirements

- FROM: `### Requirement: Current built-in-v4 inventory`
- TO: `### Requirement: Current built-in-v5 inventory`

## MODIFIED Requirements

### Requirement: Current built-in-v5 inventory
The built-in default library MUST be version `builtin-v5`. It MUST contain exactly 17 types and 207 values: the 12 closed types / 202 values of builtin-v4 plus five open, multi-select types each containing only the `none` sentinel:

| key | 中文 / English | mode | values |
|---|---|---|---:|
| `ip` | 作品 IP / IP & franchise | open multi | none only |
| `character` | 角色 / Characters | open multi | none only |
| `coser` | Coser / Cosplayer | open multi | none only |
| `source_platform` | 来源平台 / Source platform | open multi | none only |
| `source_url` | 原帖链接 / Original link | open multi | none only |

#### Scenario: Fresh library uses builtin-v5
- **WHEN** a user creates a new library
- **THEN** its tag library version is `builtin-v5`
- **AND** it has 12 closed types (202 values) and five open types with only their none value
- **AND** all five open types are multi-select

### Requirement: Pristine automatic upgrades
When a library's version and complete definitions exactly match a shipped pristine version (`builtin-v1`, `builtin-v2`, `builtin-v3` or `builtin-v4`), initialization MUST automatically apply `builtin-v5`. Any custom/edited library MUST NOT be auto-overwritten. Types whose definitions did not change MUST keep their definition hashes and active labels; changed/removed definitions follow tag expiry/cascade rules.

#### Scenario: Upgrade a pristine builtin-v4 library
- **WHEN** the app opens a library with `builtin-v4` exactly matching the shipped v4 seed
- **THEN** it becomes `builtin-v5`
- **AND** all 12 old types, 202 values and their active closed assignments remain valid without re-AI
- **AND** the five new open types exist with none only and no old open assignments

## ADDED Requirements

### Requirement: builtin-v5 open research guidance
The built-in open descriptions MUST instruct the model: identify IP names from reliable visible evidence and, when known, emit the official name and common abbreviation as separate values (e.g. `Neon Genesis Evangelion`, `EVA`); identify characters, and for cosplay emit the cosplayed character while optionally identifying the coser as a separate `coser` value; prefer `微博`, `X`, `Pixiv` for `source_platform`; write only direct original-post URLs for `source_url`; search the web when necessary and return none rather than guess or fabricate. `source_url` validation MUST require an absolute http/https URL.

#### Scenario: Unknown IP
- **WHEN** an image contains no recognizable IP evidence
- **THEN** the model returns only the `ip` none value instead of guessing
