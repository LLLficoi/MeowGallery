# Storage & Recovery Specification

## Purpose

定义 SQLite 索引、配置区/数据区、缓存、备份与故障恢复。

## Requirements

### Requirement: SQLite index and schema evolution
The system MUST persist library, tag and AI-queue state in SQLite (`library.sqlite`, WAL mode) using Windows `winsqlite3.dll` with no additional NuGet database dependency. The current schema version is 15. Upgrading an older healthy schema MUST run automatically in one transaction and preserve existing data and identities; schema v15 adds `image_tag_ai_sources` / `image_open_tag_ai_sources` for stored AI sources behind manual Overrides and backfills them from existing active AI rows.

#### Scenario: Open a healthy old schema
- **WHEN** the app opens a v7 library database
- **THEN** schema upgrades run to v15 in one transaction
- **AND** existing images, sources, assignments and their tags remain available
- **AND** `PRAGMA user_version` is 15

### Requirement: Core schema content
Schema v10 MUST include typed tag tables (`tag_types` with `multi_select` and `is_open`, `tag_values`), per-image multi-row closed assignments with primary key `(image_id, type_id, value_id)` and `definition_hash`, per-image open assignments in `image_open_tags` keyed by `(image_id, type_id, value)` with `is_none`, `assigned_by`, assigned ticks, confidence and type-level `definition_hash`, AI run ledger (`ai_tag_runs`, `ai_tag_run_images`), and persistent `exclusions`; v15 adds `image_tag_ai_sources` and `image_open_tag_ai_sources` for stored AI source rows behind manual Overrides. WAL/SHM files, locks and backups are runtime data and MUST NOT be committed.

#### Scenario: Tag assignment storage
- **WHEN** a multi-select type stores several values for one image
- **THEN** `image_tag_assignments` holds one row per `(image_id, type_id, value_id)`
- **AND** single-select types are replaced as one value per type by application logic

#### Scenario: Open assignment storage
- **WHEN** an open multi-select type stores two values for an image
- **THEN** `image_open_tags` holds two positive rows for that image/type
- **AND** selecting none clears positives and stores exactly one none row (`value=''`, `is_none=1`)

#### Scenario: Upgrade schema 9 to 10
- **WHEN** the app opens a healthy schema v9 library
- **THEN** schema upgrades to v10 in one transaction
- **AND** `tag_types.is_open` exists and defaults false for old types
- **AND** `image_open_tags` and its indexes exist
- **AND** existing closed assignments are unchanged

### Requirement: Config/Store separation and relocatable store
The system SHALL keep a small config root (settings/bootstrap) and a movable store root (SQLite index, backups, thumbnails, AI bridge). Portable mode keeps `Data/` adjacent to the executable when `portable.flag` is present. Users MUST be able to copy-and-switch, switch to an existing store, restore the previous location, or return to the default without deleting original images.

#### Scenario: Copy store to a new location
- **WHEN** the user copies the current store to a new drive and switches
- **THEN** the app reads the copied index and thumbnails from the new location
- **AND** the old location remains available for rollback
- **AND** configured store unavailability is shown as an error instead of silently creating an empty library

### Requirement: Revision backup and corruption recovery
Before a successful mutating write the system SHALL preserve the previous revision as `library.prev.sqlite`. When opening a corrupted database, the system MUST detect the corruption and prefer a healthy previous-revision backup with matching `store_id`. If recovery is impossible or the configured store is unavailable, the app MUST show a recovery screen (retry / choose location / create new default); it MUST NOT silently replace the library with an empty one.

#### Scenario: Corrupt main database at startup
- **WHEN** `library.sqlite` is corrupt but a healthy matching backup exists
- **THEN** the app restores from the backup and keeps the library usable

#### Scenario: Missing configured store
- **WHEN** the configured store directory is unavailable
- **THEN** startup reports the unavailable store and does not create a new empty library there

### Requirement: Single-process ownership
The system MUST guard a store root with an exclusive lock so two app instances cannot write the same store concurrently. A second instance MUST fail gracefully with an unavailable/lock message.

#### Scenario: Second instance opens same store
- **WHEN** another Meow Gallery instance already holds the store lock
- **THEN** the second instance does not mutate the store and reports the lock conflict

### Requirement: Thumbnail cache and memory usage
Thumbnails SHALL be decoded lazily, cached on disk under the active store, bounded in memory by a small LRU, and coalesce concurrent requests for the same image. The cache key MUST include stable `ImageId` and file signature so relocation and store migration can reuse entries. Clearing the thumbnail cache MUST only delete derived cache files for the active store.

#### Scenario: Scroll a large gallery
- **WHEN** the user scrolls through many images
- **THEN** thumbnails are decoded on demand and written to the store cache
- **AND** repeated requests for the same visible image do not trigger duplicate concurrent decodes
- **AND** leaving the viewport allows large bitmaps to leave memory via the LRU bound

### Requirement: Durable album additions
The store MUST preserve new-set suggestions during the schema upgrade and persist append targets and expected revisions. Confirmation MUST atomically consume all contributing suggestions and append the approved new IDs in order while retaining the target identity, name, order and cover.

#### Scenario: Stale target or failed write
- **WHEN** the target changed or disappeared, or the transaction fails
- **THEN** confirmation MUST NOT modify any album or create an alternative album
