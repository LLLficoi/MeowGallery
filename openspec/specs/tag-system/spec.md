# Tag System Specification

## Purpose

定义类型化标签库、单选/多选语义、人工 Override、筛选、过期、双语显示与自定义编辑。

## Requirements

### Requirement: Typed tag library model
A tag library MUST consist of ordered types; each type has a unique ASCII `key`, Chinese display `name`, optional `nameEn`, `multiSelect` flag, `isOpen` flag, `description`, and ordered values. Each type MUST have exactly one value with `isNone=true`. Closed types MUST have at least two values (one positive + none). Open types MUST have exactly one value (the `none` sentinel) and no predefined positive values. Value keys MUST be ASCII snake/kebab-safe and unique within the type; non-empty Chinese/English display names MUST be unique within the type. Both type and value display names MUST support Chinese/English fallback.

#### Scenario: Valid built-in or custom library
- **WHEN** a library is loaded or validated
- **THEN** every type has exactly one `none` and at least one positive value
- **AND** keys and display names obey uniqueness and format rules
- **AND** the interface uses `name` in Chinese mode and `nameEn` (falling back to key) in English mode

#### Scenario: Open type validation
- **WHEN** an open type has exactly one `isNone=true` value and no positive values
- **THEN** validation accepts it
- **WHEN** an open type contains any fixed positive value
- **THEN** validation rejects the library draft

### Requirement: Open-ended tag values and manual selection
An open type MUST accept free-form trimmed UTF-8 values (1–1000 characters, no control characters), at most 16 distinct values per image/type. The system MUST allow manual adding, toggling and removing and MUST provide the `none` sentinel; selecting none clears positives and selecting a positive removes none. Any active manual open row MUST freeze the whole `(image,type)` as an Override; an active manual none is a valid Override. Open assignment lookup is case-insensitive for equality but preserves the displayed value text.

#### Scenario: Add a manual open value
- **WHEN** the user enters `EVA` for an image's open `ip` type
- **THEN** `EVA` is stored as an active manual value and the whole `ip` type is a manual Override
- **AND** an AI result for that image/type is skipped until the manual assignment is replaced or expires

#### Scenario: None clears positives
- **WHEN** an open multi-select image has active values and the user selects “无”
- **THEN** positive open values are cleared and a manual none sentinel is stored
- **AND** selecting a positive value again removes the none sentinel

### Requirement: Open tag filtering and link opening
The sidebar MUST list the distinct active open values for each open type plus “全部” and “无”; open values combine with OR within a type and with AND across types, and images with no active open value match `none`. An open value must be treated as a link only when it is an absolute `http://` or `https://` URL; opening it MUST require an explicit user click, use the system browser, and MUST NOT navigate automatically.

#### Scenario: Filter by an open value
- **WHEN** active open IP values include `EVA` and the user checks it
- **THEN** only images whose active open `ip` values include `EVA` remain visible
- **AND** clearing all filters restores all images

### Requirement: Linked open tag context menu and inline open tag editing
For open tag values whose text is an absolute `http://` or `https://` URL, the right-side tag details and applied tag summary MUST expose a context menu with “复制标签路径” (copy the tag's link text to the clipboard) and “打开链接” (open the URL in the system browser only after an explicit menu selection); non-link tags MUST NOT show this menu. In the tag details editor, left-clicking an active positive open tag value MUST enter inline text editing for that value instead of toggling or clearing it; saving replaces that value with normalized text, preserves sibling values of the type, and marks the type as a manual Override, while cancelling leaves values unchanged. Selecting “无” MUST continue to clear positive values and store a manual none sentinel, `+ 添加` MUST continue to add a value, and edit mode MUST provide an explicit way to remove the edited value.

#### Scenario: Right-click a linked open tag
- **WHEN** the user right-clicks a link-valued open tag in the tag details or applied tag summary
- **THEN** a context menu displays “复制标签路径” and “打开链接”
- **AND** choosing “复制标签路径” copies the link text to the clipboard
- **AND** choosing “打开链接” opens the URL through the existing external-link action
- **WHEN** the user right-clicks a non-link tag
- **THEN** this menu is not displayed

#### Scenario: Left-click an active open tag value
- **WHEN** the user left-clicks an active positive value of an open tag in the tag details editor
- **THEN** the value enters inline text editing prefilled with its current text instead of being removed or cleared
- **WHEN** the user saves a changed text
- **THEN** the value is replaced with the normalized new text, sibling values are preserved, and the open type becomes a manual Override
- **WHEN** the user cancels editing
- **THEN** the original value and sibling values remain unchanged

#### Scenario: Clear or remove open values
- **WHEN** the user left-clicks the open type's “无” option
- **THEN** positive values are cleared and a manual none sentinel is stored
- **WHEN** the user chooses remove while editing an active value
- **THEN** only that value is removed and the remaining values stay active

### Requirement: Preserve AI source behind manual Override and support reverting to AI
The system SHALL persist the latest AI-recognized result per `(image,type)` independently from the active effective assignment, including value, confidence, assignment time and definition fingerprint, for both closed and open types. When a `(image,type)` has an active manual Override, applying new AI results MUST still validate and update the stored AI source without changing the active manual assignment and while preserving existing `skippedManual` accounting. Manual selection, manual editing and manual removal MUST NOT delete the stored AI source. Expired stored AI source rows MUST NOT become active on revert and MUST be cleaned together with expired assignments on the next AI update. Schema v15 MUST store stored AI sources in `image_tag_ai_sources` and `image_open_tag_ai_sources`; upgrading from v14 MUST create these tables and backfill them from existing `assigned_by='ai'` rows.

The system MUST provide a per-`(image,type)` revert operation that removes the active manual Override and restores the unexpired stored AI source rows as active AI assignments, preserving their confidence and timestamps; if no stored AI source exists, the type returns to unlabeled/default none. After a revert the stored AI source remains available for future manual overrides. The tag details UI MUST expose a “恢复为 AI” / “Revert to AI” action on active manual Override types and report whether AI source was restored or the manual Override was cleared.

#### Scenario: Manual override preserves and refreshes stored AI source
- **WHEN** AI assigns `content=illustration` and the user manually sets `content=photo`
- **THEN** the active assignment remains manual `photo`
- **AND** the stored AI source still records `illustration` with its confidence and timestamp
- **WHEN** a later AI result assigns `content=anime_frame` for the same image
- **THEN** `skippedManual` still counts that type and the active assignment remains manual `photo`
- **AND** the stored AI source is updated to `anime_frame`

#### Scenario: Revert manual Override to AI source
- **WHEN** the user activates “恢复为 AI” for that type
- **THEN** the manual assignment is removed and the stored unexpired AI `anime_frame` becomes the active AI assignment
- **AND** the stored AI source remains preserved
- **WHEN** the user manually overrides the type again and reverts with no stored AI source available
- **THEN** the manual assignment is removed and the type returns to unlabeled/default none

#### Scenario: Open tags and expired stored AI source
- **WHEN** a manual open `source_url` or `ip` override exists while AI returns new open values
- **THEN** the active open values remain manual and the stored AI open values are updated
- **WHEN** the tag library definition changes so stored AI source rows are expired and the user reverts
- **THEN** expired stored AI rows are not restored as active AI assignments
- **AND** the next AI update removes expired stored AI rows and expired assignments

#### Scenario: Migrate v14 stored AI source
- **WHEN** a v14 database with active `assigned_by='ai'` rows upgrades to v15
- **THEN** the stored AI source tables exist and contain copies of those AI rows
- **AND** existing manual rows remain active without inventing stored AI source

### Requirement: Single-select and multi-select assignment semantics
For a single-select type the system MUST keep at most one current assignment per image/type; selecting a value replaces the previous value and selecting `none` is a valid manual override. For a multi-select type the system MUST allow several rows per image/type; selecting a positive value adds it, selecting an already-selected value removes it, removing the last positive value falls back to `none`, selecting `none` clears all other values, and `none` MUST NOT coexist with positive values.

#### Scenario: Toggle multi-select values
- **WHEN** a multi-select image row is unlabeled and the user selects two positive values
- **THEN** both values are highlighted and stored as two manual rows
- **WHEN** the user clicks one selected value again
- **THEN** only that value is removed and the other remains selected
- **WHEN** the last positive value is removed
- **THEN** `none` becomes selected

#### Scenario: Single-select replacement
- **WHEN** the user selects another value of a single-select type
- **THEN** the previous assignment for that image/type is replaced

### Requirement: Manual Override precedence
Any active manual assignment MUST be a human Override for its `(image, type)`. AI suggestions MUST NOT add, remove or replace any value of a type that has an active manual row; for single-select this means the chosen value, for multi-select this freezes the entire type selection. Selecting any value as manual MUST clear/override prior AI rows of that type. Manual rows remain distinguishable from AI rows in the UI (`人工 · Override` / `AI` / `未标注`).

#### Scenario: AI result encounters a manual type
- **WHEN** an AI result contains a value for a type that already has a manual row on that image
- **THEN** the suggestion for that type is skipped and counted as skipped manual
- **AND** the manual value(s) stay unchanged
- **AND** the AI may still write other non-manual types for the same image

### Requirement: Tag change expiry and cascade
Changing a type/value `key` or deleting it MUST immediately cascade-remove affected assignments. Changing a type's name/nameEn/description, a value's name/nameEn, its `isNone` flag, toggling single/multi mode, or toggling `isOpen` MUST mark old assignments for that definition as expired instead of silently keeping them. For open types the definition hash is type-level (the whole type is one definition; there are no fixed values). Expired tombstones MUST display “过期 · 待更新”, MUST NOT count as active manual Override, MUST NOT match filters or enter `existingTags`, and MUST be cleared/replaced for that image on its next AI update. Pure reordering, adding sibling values/types or adding unrelated types MUST NOT expire unaffected assignments. Removing a value from a multi-select type removes only assignments of that value; renaming one value expires only rows referencing that value where the definition hash is value-scoped. Removing an open type cascades its open rows; switching it to closed clears them.

#### Scenario: Rename one value of a multi type
- **WHEN** one value's display name changes in a multi-select type
- **THEN** assignments using that value are expired
- **AND** assignments using sibling values of the same type remain active
- **AND** the next AI update for an affected image clears expired rows and writes the current tags

#### Scenario: Toggle multi-select flag
- **WHEN** an existing single-select type is switched to multi-select
- **THEN** old definition-hash assignments of that type become expired and can be rewritten

#### Scenario: Change open type guidance
- **WHEN** the description of an open type is edited and a new library version is applied
- **THEN** its old active open assignments become expired tombstones
- **AND** the next AI update for those images clears the tombstones

#### Scenario: Switch a closed type to open
- **WHEN** a closed type is switched to open
- **THEN** its old closed assignments expire
- **AND** new open values are accepted after the change is applied

### Requirement: Filtering semantics for tags
The tag filter MUST include “All” and every value including `none` for each type. Single-select types expose one chosen filter value; multi-select filter options behave as checkboxes and combine with OR inside the type. Different types combine with AND. An image with no active assignment for a type is treated like that type's `none` for filtering; expired rows are ignored for matching.

#### Scenario: Multi-select tag filter
- **WHEN** values A and B are both checked in a multi-select type
- **THEN** images matching A or B are shown
- **WHEN** a value is unchecked and none remain checked
- **THEN** that type no longer restricts results (All)

### Requirement: Custom tag library editor and JSON codec
The settings window MUST provide a structured tag-library editor with type list (add/remove/move), type fields (key, Chinese name, English name, description, multi-select checkbox, open-type checkbox), value rows (key, Chinese/English name, `none` radio, add/remove/move), live change preview, validation, confirmation and save/apply. It MUST support JSON import/export, built-in defaults and generating a new `custom-YYYYMMDD-HHmmss-xxxx` version. The JSON schema MUST round-trip `version`, types with `key/name/nameEn/multiSelect/isOpen/description`, and values with `key/name/nameEn/isNone`. Restoring defaults MUST use the current built-in seed version. Applying a changed library MUST cancel queued AI runs that used the old definition to prevent stale results.

#### Scenario: Export and re-import custom library
- **WHEN** a library with single and multi types is serialized and parsed again
- **THEN** all type/value names, English names, descriptions, `multiSelect` and `isNone` flags are preserved
- **AND** applying the library keeps matching type/value IDs for unchanged assignments

#### Scenario: Destructive edit confirmation
- **WHEN** a saved draft removes types/values or expires assignments
- **THEN** the editor previews removed/expired counts (including manual) before confirmation

### Requirement: Bilingual tag display
`AppSettings.TagDisplayLanguage` MUST support Chinese (`zh-CN`, default) and English (`en-US`) and persist. Switching the top-bar `中文 / EN` control MUST immediately refresh sidebar tag filters, right-side tag rows, source labels and accessible names without changing stored keys, IDs or selection.

#### Scenario: Switch to English
- **WHEN** the user switches to EN
- **THEN** built-in types/values display their `nameEn`, custom blanks fall back to their key
- **AND** after restarting the English choice persists

### Requirement: Game captures and official CG release evidence
The built-in library SHALL classify gameplay screenshots, game menus, game CG and game wallpapers as game regardless of official status and retain an optional open URL for a verified official release grouping the specific CG. The link MUST NOT be required to assign the game label or group images. Existing assignments in pristine v5 MUST survive upgrade and custom libraries MUST remain unchanged.

#### Scenario: No release found
- **WHEN** research finds only a repost or game homepage
- **THEN** it MUST return none for the official CG set URL
