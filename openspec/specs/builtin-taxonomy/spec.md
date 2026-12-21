# Built-in Tag Library Specification

## Purpose

定义随应用发布的内置标签库版本、词表与自动升级规则。当前版本为 `builtin-v4`。

## Requirements

### Requirement: Current built-in-v4 inventory
The built-in default library MUST be version `builtin-v4`. It MUST contain exactly 12 types and 202 values (25 values in two single-select types + 187 values in ten multi-select types, including one `none` per type):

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

#### Scenario: Fresh library uses builtin-v4
- **WHEN** a user creates a new library
- **THEN** its tag library version is `builtin-v4`
- **AND** it has the 12 types and 202 values above, each type with exactly one `none`
- **AND** content/rating are single-select while the other ten types are multi-select

### Requirement: Content and rating values
The single-select `content` type MUST keep: `photo`, `illustration`, `anime_frame`, `game_cg`, `comic`, `sketch`, `render_3d`, `ui_screenshot`, `meme`, `text` plus `none=无法判断`. The single-select `rating` type MUST be 全年龄 `general` / 色图 `suggestive` / 黄图 `explicit` plus `none=无法判断`; its description MUST judge visible adult level without inferring character age and MUST NOT treat a cute/young-looking art style by itself as suggestive/explicit.

#### Scenario: Rating alternatives
- **WHEN** the model evaluates an image's rating
- **THEN** it chooses one of general/suggestive/explicit, or none when unable to judge/not applicable
- **AND** `none` is not a fourth adult tier

### Requirement: Closeup is multi-select
`closeup` MUST allow multiple visible body-part closeups including `foot`, `hand`, `chest`, `legs`, `thighs`, `hips`, `armpits`, `navel`; it also keeps `no_closeup` (person present but no explicit body-part closeup) and `none` (no person / not applicable / cannot judge). Its description MUST state that `no_closeup` is mutually exclusive with body-part values and `none` is the system none value.

#### Scenario: Multiple closeups on one image
- **WHEN** foot and chest closeups are both clearly visible and the model returns both
- **THEN** both values are accepted for the same image
- **AND** a manual selection of foot+chest is stored as two active rows

### Requirement: Foot decoration vocabulary
`foot_decor` MUST contain these 17 positive values plus `none`: `cotton_socks` 棉袜, `black_stockings` 黑丝, `white_stockings` 白丝, `other_color_stockings` 其他颜色丝袜, `thighhighs` 过膝袜, `garter_belt` 吊袜带, `tabi_socks` 足袋, `barefoot` 裸足, `high_heels` 高跟鞋, `mary_janes` 玛丽珍鞋, `loafers` 乐福鞋, `sneakers` 运动鞋, `boots` 靴子, `sandals` 凉鞋, `slippers` 拖鞋, `japanese_sandals` 木屐/草履, `other_shoes` 其他鞋. Its description MUST distinguish white cotton socks (`cotton_socks`, not `white_stockings`), silk colors/materials, over-knee style, shoes, and MUST state that barefoot is not combined with socks/shoes while socks/stockings+shoes may combine.

#### Scenario: Stockings plus shoes
- **WHEN** an image shows black stockings and high heels
- **THEN** both `black_stockings` and `high_heels` can be stored for `foot_decor`

#### Scenario: White cotton socks
- **WHEN** an image shows ordinary white cotton socks
- **THEN** `cotton_socks` applies, not `white_stockings` (which denotes white silk/hosiery)

### Requirement: Accessories has no duplicate legwear/shoes
`accessories` MUST contain 17 positive values (glasses, sunglasses, mask, eyepatch, blindfold, hat, hair_ornament, ribbon, crown, veil, choker, necklace, earrings, gloves, bag, headphones, scarf) plus `none`, and MUST NOT contain `stockings`, `thighhighs`, `pantyhose`, `garter_belt`, `boots` or `high_heels`; those concepts belong to `foot_decor`.

#### Scenario: Upgrade removes duplicate values
- **WHEN** an older library contains an accessories assignment to `thighhighs`
- **THEN** that value is removed from accessories by the v4 upgrade and its old assignment is cascade-cleared

### Requirement: Pristine automatic upgrades
When a library's version and complete type/value definitions exactly match a shipped pristine version (`builtin-v1`, `builtin-v2` or `builtin-v3`), initialization MUST automatically apply `builtin-v4` with its version and seed. Any custom/edited library MUST NOT be auto-overwritten. Types whose definitions did not change MUST keep their definition hashes and active labels; changed/removed definitions follow tag expiry/cascade rules.

#### Scenario: Upgrade a pristine builtin-v3 library
- **WHEN** the app opens a library with `builtin-v3` exactly matching the shipped v3 seed
- **THEN** it becomes `builtin-v4`
- **AND** original content/rating/outfit/etc unaffected assignments remain valid
- **AND** old closeup/accessories rows become expired where definitions changed
- **AND** new foot_decor exists with no old assignments

#### Scenario: Customized library is left alone
- **WHEN** a library has version `builtin-v2` or `builtin-v3` but any definition was edited
- **THEN** initialization does not apply the built-in seed automatically

### Requirement: Export snapshot consistency
`tag-library/builtin-v4.json` MUST be a definition-only export of the built-in-v4 seed in tag-library JSON format (`version`, `types` with `multiSelect`/`description`/`nameEn`, `values` with `isNone`/`nameEn`). It MUST NOT contain images, assignments, paths or AI runs and MUST be importable by the tag-library editor.

#### Scenario: Re-import snapshot
- **WHEN** the user imports `tag-library/builtin-v4.json` in the tag-library editor
- **THEN** the parse succeeds with version `builtin-v4`, 12 types and 202 values
- **AND** all single/multi flags and bilingual names match the seed
