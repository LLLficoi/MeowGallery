## MODIFIED Requirements

### Requirement: SQLite index and schema evolution
The system MUST persist library, tag and AI-queue state in SQLite (`library.sqlite`, WAL mode) using Windows `winsqlite3.dll` with no additional NuGet database dependency. The current schema version is 10. Upgrading an older healthy schema MUST run automatically in one transaction and preserve existing data and identities; schema v10 adds `tag_types.is_open` and `image_open_tags`.

#### Scenario: Upgrade schema 9 to 10
- **WHEN** the app opens a healthy schema v9 library
- **THEN** schema upgrades to v10 in one transaction
- **AND** `tag_types.is_open` exists and defaults false for old types
- **AND** `image_open_tags` and its indexes exist
- **AND** existing 9480 closed assignments are unchanged

### Requirement: Core schema content
Schema v10 MUST include typed tag tables (`tag_types` with `multi_select` and `is_open`, `tag_values`), per-image multi-row closed assignments with primary key `(image_id, type_id, value_id)` and `definition_hash`, open per-image assignments in `image_open_tags` keyed by `(image_id,type_id,value)` with `is_none`, `assigned_by`, ticks, confidence and type-level `definition_hash`, AI run ledger and persistent `exclusions`. WAL/SHM files, locks and backups are runtime data and MUST NOT be committed.

#### Scenario: Open assignment storage
- **WHEN** an open multi-select type stores two values for an image
- **THEN** `image_open_tags` holds two positive rows for that image/type
- **AND** selecting none clears positives and stores exactly one none row (`value=''`, `is_none=1`)
