# Tag System Specification

## Purpose

定义类型化标签库、单选/多选语义、人工 Override、筛选、过期、双语显示与自定义编辑。

## Requirements

### Requirement: Typed tag library model
A tag library MUST consist of ordered types; each type has a unique ASCII `key`, Chinese display `name`, optional `nameEn`, `multiSelect` flag, `description`, and at least two ordered values. Each type MUST have exactly one value with `isNone=true`. Value keys MUST be ASCII snake/kebab-safe and unique within the type; non-empty Chinese/English display names MUST be unique within the type. Both type and value display names MUST support Chinese/English fallback.

#### Scenario: Valid built-in or custom library
- **WHEN** a library is loaded or validated
- **THEN** every type has exactly one `none` and at least one positive value
- **AND** keys and display names obey uniqueness and format rules
- **AND** the interface uses `name` in Chinese mode and `nameEn` (falling back to key) in English mode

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
Changing a type/value `key` or deleting it MUST immediately cascade-remove affected assignments. Changing a type's name/nameEn/description, a value's name/nameEn, its `isNone` flag, or toggling single/multi mode MUST mark old assignments for that definition as expired instead of silently keeping them. Expired tombstones MUST display “过期 · 待更新”, MUST NOT count as active manual Override, MUST NOT match filters or enter `existingTags`, and MUST be cleared/replaced for that image on its next AI update. Pure reordering, adding sibling values/types or adding unrelated types MUST NOT expire unaffected assignments. Removing a value from a multi-select type removes only assignments of that value; renaming one value expires only rows referencing that value where the definition hash is value-scoped.

#### Scenario: Rename one value of a multi type
- **WHEN** one value's display name changes in a multi-select type
- **THEN** assignments using that value are expired
- **AND** assignments using sibling values of the same type remain active
- **AND** the next AI update for an affected image clears expired rows and writes the current tags

#### Scenario: Toggle multi-select flag
- **WHEN** an existing single-select type is switched to multi-select
- **THEN** old definition-hash assignments of that type become expired and can be rewritten

### Requirement: Filtering semantics for tags
The tag filter MUST include “All” and every value including `none` for each type. Single-select types expose one chosen filter value; multi-select filter options behave as checkboxes and combine with OR inside the type. Different types combine with AND. An image with no active assignment for a type is treated like that type's `none` for filtering; expired rows are ignored for matching.

#### Scenario: Multi-select tag filter
- **WHEN** values A and B are both checked in a multi-select type
- **THEN** images matching A or B are shown
- **WHEN** a value is unchecked and none remain checked
- **THEN** that type no longer restricts results (All)

### Requirement: Custom tag library editor and JSON codec
The settings window MUST provide a structured tag-library editor with type list (add/remove/move), type fields (key, Chinese name, English name, description, multi-select checkbox), value rows (key, Chinese/English name, `none` radio, add/remove/move), live change preview, validation, confirmation and save/apply. It MUST support JSON import/export, built-in defaults and generating a new `custom-YYYYMMDD-HHmmss-xxxx` version. The JSON schema MUST round-trip `version`, types with `key/name/nameEn/multiSelect/description`, and values with `key/name/nameEn/isNone`. Restoring defaults MUST use the current built-in seed version. Applying a changed library MUST cancel queued AI runs that used the old definition to prevent stale results.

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
