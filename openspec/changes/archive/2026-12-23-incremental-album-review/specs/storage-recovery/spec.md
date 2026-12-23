## MODIFIED Requirements

### Requirement: SQLite index and schema evolution
The system MUST persist library, tag and AI-queue state in SQLite (`library.sqlite`, WAL mode) using Windows `winsqlite3.dll` with no additional NuGet database dependency. The current schema version is 13. Upgrading an older healthy schema MUST run automatically in one transaction and preserve existing data and identities; schema v13 adds nullable `target_album_id` and `target_revision` to `album_candidates` for incremental review.

#### Scenario: Open a healthy old schema
- **WHEN** the app opens a v7 library database
- **THEN** schema upgrades run to v13 in one transaction
- **AND** existing images, sources, assignments and their tags remain available
- **AND** `PRAGMA user_version` is 13

## ADDED Requirements

### Requirement: Durable album additions
The store MUST preserve new-set suggestions during the schema upgrade and persist append targets and expected revisions. Confirmation MUST atomically consume all contributing suggestions and append the approved new IDs in order while retaining the target identity, name, order and cover.

#### Scenario: Stale target or failed write
- **WHEN** the target changed or disappeared, or the transaction fails
- **THEN** confirmation MUST NOT modify any album or create an alternative album
