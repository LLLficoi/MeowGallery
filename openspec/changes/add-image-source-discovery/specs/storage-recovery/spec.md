## MODIFIED Requirements

### Requirement: SQLite index and schema evolution

The system MUST persist library, tag and AI queue state in `library.sqlite` (WAL, Windows `winsqlite3.dll`, no additional NuGet database dependency). Healthy older stores MUST automatically upgrade to v16 in one transaction preserving data and identities. The v15 step creates `image_tag_ai_sources` and `image_open_tag_ai_sources` behind manual Overrides and backfills active AI rows. The v16 step adds source discovery records without inferring proof from labels.

#### Scenario: Open a healthy old schema
- **WHEN** the app opens a v7 library database
- **THEN** schema upgrades run to v16 in one transaction
- **AND** existing images, sources, assignments and their tags remain available
- **AND** `PRAGMA user_version` is 16

#### Scenario: Upgrade a v15 store
- **WHEN** the store contains legacy model links, manual choices and active or stored AI values
- **THEN** migration preserves the values and identities without network access, activating new providers or manufacturing verified records
- **AND** migration failure rolls back data and schema version together

## ADDED Requirements

### Requirement: Durable source evidence and research progress

The active store MUST persist stable post identities, accounts and their evidence, image-version to post associations, attachment identifiers, attribution and match results, policy versions, review decisions and per-platform progress. It MUST distinguish verified, historical, legacy and user decisions. Normalized observations MUST exclude credentials, query secrets, raw responses, original media and session data. Derived fingerprint caches MUST be versioned and independently clearable.

#### Scenario: Retry and restart
- **WHEN** a store with verified results, pending leads and exclusions is reopened or copied through store migration
- **THEN** those records still resolve to the same images and posts without network access
- **AND** clearing derived caches does not clear review decisions, verified associations or tags

#### Scenario: Changed or removed file
- **WHEN** an indexed file is replaced with a different version or its image is removed
- **THEN** previous evidence and pending operations cannot establish a match for the new version or a different image
- **AND** removing an image releases its associations while retaining posts still used by other images

### Requirement: Atomic source application and recovery

The system MUST apply verified associations and the corresponding tag projection, stored AI sources and apply status atomically under existing store identity, revision backup and transaction rules. Separately checkpointed candidates and progress MUST NOT count as applied results. Obsolete, cancelled or superseded operations MUST NOT change effective values.

#### Scenario: Failed commit
- **WHEN** an error occurs after staging an association and before tag and ledger updates complete
- **THEN** recovery exposes the previous consistent applied state
- **AND** retrying the bound result does not duplicate evidence or assignments

#### Scenario: Cached verification expires
- **WHEN** the matcher or decision policy changes or a previously verified post becomes inaccessible
- **THEN** historical evidence remains distinguishable from a current check
- **AND** outdated cached scores cannot independently confirm a new association
