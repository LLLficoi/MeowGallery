## ADDED Requirements

### Requirement: Open-ended tag types and values
The tag library SHALL support `isOpen` types whose positive values are not predefined. An open type MUST keep exactly one `isNone` value and MUST have no fixed positive `tag_values`. Valid open values SHALL be trimmed UTF-8 text of 1–1000 characters without control characters, at most 16 distinct values per image/type. The system MUST allow manual adding/toggling/removing and the `none` sentinel, with the same typed manual Override and expiry semantics as closed types.

#### Scenario: Add a manual open value
- **WHEN** the user enters `EVA` for an image's open `ip` type
- **THEN** `EVA` is stored as an active manual value and the whole `ip` type is a manual Override
- **AND** an AI result for that image/type is skipped until the manual assignment expires or is replaced

#### Scenario: None clears positives
- **WHEN** an open multi-select image has active values and the user selects “无”
- **THEN** positive open values are cleared and a manual none sentinel is stored
- **AND** selecting a positive value again removes the none sentinel

### Requirement: Open tag filtering and links
Filtering MUST list the distinct active open values for each open type plus “全部” and “无”; open values combine with OR within a type and with AND across types, and images with no active open value match `none`. Values beginning with an absolute `http://` or `https://` URL MUST expose a user-clicked link opener using the system browser, and MUST NOT navigate on their own.

#### Scenario: Filter by an open value
- **WHEN** active open IP values include `EVA` and the user checks it in the sidebar
- **THEN** only images whose active open `ip` values include `EVA` remain visible
- **AND** clearing the filter restores all images

### Requirement: Open definition expiry
Changing an open type's key/name/nameEn/description/multiSelect/isOpen or its none definition MUST expire its existing open assignments. Removing the type MUST cascade-delete them; switching it to closed MUST clear its open assignments. Expired rows MUST be ignored for filtering, Override detection and existingTags, and cleared on the image's next AI update.

#### Scenario: Change open type guidance
- **WHEN** the description of an open type is edited and a new library version is applied
- **THEN** its old active open assignments become expired tombstones
- **AND** the next AI update for those images clears the tombstones

## MODIFIED Requirements

### Requirement: Typed tag library model
A tag library MUST consist of ordered types; each type has a unique ASCII `key`, Chinese display `name`, optional `nameEn`, `multiSelect` flag, `isOpen` flag, `description`, and ordered values. Each type MUST have exactly one value with `isNone=true`. Closed types MUST have at least one positive value; open types MUST have no positive values. Keys and display names keep existing format/uniqueness rules; Chinese/English display fallback remains.

#### Scenario: Open type validation
- **WHEN** an open type has exactly one `isNone=true` value and no positive values
- **THEN** validation accepts it
- **WHEN** an open type contains a fixed positive value
- **THEN** validation rejects the library draft

### Requirement: Tag change expiry and cascade
Changing a type/value `key` or deleting it MUST immediately cascade-remove affected assignments. Changing a type's name/nameEn/description, a value's name/nameEn, its `isNone` flag, toggling single/multi mode, or toggling `isOpen` MUST mark old assignments for that definition as expired instead of silently keeping them. For open types the definition hash is type-level (the whole type is one definition). Expired tombstones MUST display “过期 · 待更新”, MUST NOT count as active manual Override, MUST NOT match filters or enter `existingTags`, and MUST be cleared/replaced for that image on its next AI update. Pure reordering, adding sibling values/types or adding unrelated types MUST NOT expire unaffected assignments.

#### Scenario: Switch a closed type to open
- **WHEN** a closed type is switched to open
- **THEN** its old closed assignments expire
- **AND** new open values are accepted after the change is applied
