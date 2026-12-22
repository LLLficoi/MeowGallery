# Storage and Recovery Delta

## MODIFIED Requirements

### Requirement: SQLite index and schema evolution
The system MUST persist library, tag and AI-queue state in SQLite (`library.sqlite`, WAL mode) using Windows `winsqlite3.dll` with no additional NuGet database dependency. The current schema version is 11. Upgrading an older healthy schema MUST run automatically in one transaction and preserve existing data and identities. Schema v10 adds `tag_types.is_open` and `image_open_tags` and v11 adds photo albums and pending discovery candidates.

#### Scenario: Open a healthy old schema
- **WHEN** the app opens a v7 library database
- **THEN** schema upgrades run to v11 in one transaction
- **AND** existing images, sources, assignments and their tags remain available
- **AND** `PRAGMA user_version` is 11

### Requirement: Core schema content
Schema v11 MUST retain typed tags (`tag_types` with `multi_select` and `is_open`, `tag_values`), closed and open assignments, the AI ledger (`ai_tag_runs`, `ai_tag_run_images`) and persistent `exclusions`. It MUST store albums, ordered members, cover source, revision and pending candidates with member references and file signatures in the same database. WAL/SHM files, locks and backups are runtime data and MUST NOT be committed.

#### Scenario: Tag assignment storage
- **WHEN** a multi-select type stores several values for one image
- **THEN** `image_tag_assignments` holds one row per primary key `(image_id, type_id, value_id)` with `definition_hash`
- **AND** single-select types are replaced as one value per type by application logic

#### Scenario: Open assignment storage
- **WHEN** an open multi-select type stores two values for an image
- **THEN** `image_open_tags` holds two positive rows keyed by `(image_id, type_id, value)` with `is_none`, `assigned_by`, assigned ticks, confidence and type-level `definition_hash`
- **AND** selecting none clears positives and stores exactly one none row (`value=''`, `is_none=1`)

#### Scenario: Upgrade schema 9 to 10
- **WHEN** the app opens a healthy schema v9 library
- **THEN** the v9 to v10 migration runs before the v11 migration in the same transaction
- **AND** `tag_types.is_open` exists and defaults false for old types
- **AND** `image_open_tags` and its indexes exist
- **AND** existing closed assignments are unchanged

#### Scenario: Upgrade schema 10 to 11
- **WHEN** a healthy v10 library opens
- **THEN** the album, membership, candidate and candidate member tables are created empty and both schema version markers become 11 in one transaction
- **AND** StoreId, ImageIds, sources, exclusions, tag assignments and pending AI tag runs are preserved
- **AND** a failed upgrade rolls back tables and version markers together

## ADDED Requirements

### Requirement: Atomic album lifecycle in the active store
Album writes MUST participate in the existing store revision, backup, relocation and recovery mechanisms. Membership MUST enforce unique image IDs and unique positions per album. A committed cover MUST reference a current member. Photo and source deletions MUST repair albums and invalidate affected suggestions in the same transaction. Album data MUST NOT include original or derived image bytes, prompts, credentials or raw model responses.

#### Scenario: Roll back an interrupted delete
- **WHEN** a library deletion fails between image removal and album repair
- **THEN** reopening the index shows the earlier photos, albums, covers and candidates together with no dangling references

#### Scenario: Relocate and recover
- **WHEN** the store is copied to another drive or restored from a healthy matching backup
- **THEN** album order, cover choices and pending suggestions correspond to the loaded revision
- **AND** clearing thumbnail caches does not remove any of those records
