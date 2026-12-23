# Tag System Delta

## ADDED Requirements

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
