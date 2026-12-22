# Storage and Recovery Delta

## MODIFIED Requirements

### Requirement: SQLite index and schema evolution
The system MUST persist library, tags and AI queues in SQLite (library.sqlite, WAL) via Windows winsqlite3.dll without new NuGet database dependencies. Upgrades to v12 MUST run automatically in one transaction preserving data and identities. v10 adds open tags, v11 albums and pending discovery candidates, v12 recoverable tagging operations, stage records and visual reuse.

#### Scenario: Open a healthy old schema
- **WHEN** the app opens a v7 library database
- **THEN** schema upgrades run through v12 in one transaction
- **AND** existing images, sources, assignments and their tags remain available
- **AND** both version markers including PRAGMA user_version are 12

### Requirement: Core schema content
Schema v12 MUST retain tag_types (multi_select, is_open), tag_values, closed and open assignments, ai_tag_runs, ai_tag_run_images, exclusions, albums, ordered members, cover source, revision and pending candidates with references and file signatures. It MUST add per-image operations, stage relationships, research decisions and disposable visual reuse records. WAL/SHM files, locks, caches and backups MUST NOT enter the repository.

#### Scenario: Tag assignment storage
- **WHEN** a multi-select type stores several values for one image
- **THEN** image_tag_assignments holds one row per primary key (image_id, type_id, value_id) with definition_hash
- **AND** single-select types are replaced as one value per type by application logic

#### Scenario: Open assignment storage
- **WHEN** an open multi-select type stores two values for an image
- **THEN** image_open_tags holds two positive rows keyed by (image_id, type_id, value) with is_none, assigned_by, assigned ticks, confidence and type-level definition_hash
- **AND** selecting none clears positives and stores exactly one none row with an empty value and is_none=1

#### Scenario: Upgrade schema 9 to 10
- **WHEN** the app opens a healthy schema v9 library
- **THEN** the v9 to v10 migration runs before later migrations in the same transaction
- **AND** tag_types.is_open defaults false for old types, image_open_tags and its indexes exist, and existing closed assignments are unchanged

#### Scenario: Upgrade schema 10 to 11
- **WHEN** a healthy v10 library opens
- **THEN** the album, membership, candidate and candidate member tables are created empty before v12
- **AND** StoreId, ImageIds, sources, exclusions, tag assignments and pending AI tag runs are preserved

#### Scenario: Upgrade schema 11 to 12
- **WHEN** a v11 library contains albums, pending discovery candidates, applied and queued AI runs
- **THEN** the upgrade retains all identities, album data, candidates, original run bindings and history without scheduling new requests
- **AND** a failed upgrade rolls back tables and version markers together

## ADDED Requirements

### Requirement: Configuration and operation boundaries
ConfigRoot MUST retain non-secret strategies, profile references, source choices and limits. Credentials MUST remain local. StoreRoot MUST retain batch and operation IDs, stage, parent run, attempt, reason, scope, image version, strategy and destination fingerprints. Stage records MUST NOT contain credentials, image bytes, prompts or raw responses.

#### Scenario: Move a pending operation
- **WHEN** StoreRoot is relocated
- **THEN** the operation retains its original stage and destinations without copying credentials

#### Scenario: Strategy change during credential migration
- **WHEN** a legacy plaintext key is still pending migration
- **THEN** saving a strategy MUST fail without rewriting the settings file or changing the in-memory strategy

### Requirement: Durable stage transitions
Visual write-back MUST atomically persist assignments, run status and a terminal decision or uniquely identified follow-up plan. Plans MUST participate in store revision, backup, relocation and recovery. Reconciliation MUST prefer existing inbox results and MUST NOT recreate cancelled, superseded or applied work.

#### Scenario: Crash after visual commit
- **WHEN** the application exits after committing a research plan but before publishing its outbox file
- **THEN** restart restores the visual tags and materializes exactly one pending research run with its original binding
- **AND** repeated recovery does not duplicate the run or resubmit the visual stage

#### Scenario: Pending result after relocation
- **WHEN** the relocated store contains a matching research inbox result but no local provider key
- **THEN** offline polling validates and applies the result once without a network request
- **AND** a restored cancelled plan cannot publish another outbox file

### Requirement: Exact visual result reuse
Only automatic import and fill MAY reuse visual AI values and confidences from a fully applied, validated visual stage in this store. Manual values and research results MUST NOT be cached. Reuse MUST match file digest, profile, endpoint, adapter, model, encoding and prompt versions, library version, definition digest and exact scope. Hits MUST pass inbox, manual, expiry and Smart checks with current IDs. Explicit refreshes MUST bypass reuse.

#### Scenario: Duplicate file under a new identity
- **WHEN** an identical file is imported under another ImageId with matching settings and scope and a valid visual cache entry
- **THEN** its visual stage can complete without an HTTP request using its own identifiers
- **AND** a manual override made before application still wins

#### Scenario: Changed input or forced refresh
- **WHEN** the file bytes, model, endpoint, requested types or their definitions differ, or the user selects visual refresh
- **THEN** no cached value is applied and eligible targets use the configured visual service

#### Scenario: Missing or damaged record
- **WHEN** a visual cache entry is missing or invalid
- **THEN** eligible work continues normally without applying the damaged entry

#### Scenario: Clear the cache
- **WHEN** the user clears visual reuse data
- **THEN** committed tags, research plans, AI history, albums and current image identities remain intact
