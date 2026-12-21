# AI Tagging Specification

## Purpose

定义自动标签任务、校验回写、内置 DSH CLI 处理器、队列和人工 Override 保护。

## Requirements

### Requirement: Tagging job document
A bridge/CLI tagging job (`TaggingJobDocument`, `schemaVersion=1`) MUST include `kind="MeowGallery.TagJob"`, optional `runId`/`reason`, `generatedAt`, `libraryVersion`, `instructions`, the full active `types` (key/name/nameEn/description/`multiSelect`/ordered values with `isNone` and `nameEn`), and `images` (exact imageId, absolute path, fileName, width, height, fileSize, and active `existingTags` with type/value/source/confidence). Expired assignments and manual-inactive tombstones MUST be excluded from existingTags. Manual assignments MUST be listed with `source="manual"`; multi manual values appear as multiple rows of the same type.

#### Scenario: Export a job for a selected image
- **WHEN** the app exports a tag job for images under builtin-v4
- **THEN** the job carries all 12 type definitions with their multiSelect flags and active existing tags
- **AND** expired tombstones are omitted

### Requirement: Multi-select AI result rules
The instructions and built-in DSH prompt MUST tell the model: for `multiSelect=false` choose exactly one allowed value; for `multiSelect=true` choose every applicable value as one `tags[]` entry per chosen value (same `type` may repeat with different values); if none apply choose only the type's `isNone` value, never `isNone` plus positive values. Only keys in `types[].values` are allowed; confidence MUST be 0..1; output only JSON matching the job's libraryVersion and imageIds.

#### Scenario: Multi result accepted
- **WHEN** an image result contains two different positive values of the same multi-select type
- **THEN** validation accepts both and the service can write two assignment rows

#### Scenario: Invalid combinations rejected
- **WHEN** a result repeats the same type/value, returns two values for a single-select type, or combines a multi-select `none` with a positive value
- **THEN** validation rejects the whole result document and writes no suggestions

### Requirement: Validation and write-back semantics
Result decoding MUST validate schemaVersion=1, runId matches the job, libraryVersion matches the current library, known image/type/value keys, and uniqueness/selection-mode rules. Applying an AI result MUST clear expired tombstones for the target images, skip any `(image,type)` with an active manual row (counting skippedManual), replace the previous AI rows of each affected `(image,type)` with the new complete AI set in one transaction (multiple rows for multi), and update the AI ledger. Unknown images/keys are counted/skipped or fail validation; they MUST NOT throw and corrupt the library.

#### Scenario: Update non-manual multi type
- **WHEN** an image has old AI values `{A,B}` for a multi type and a new result returns `{B,C}`
- **THEN** its AI rows for that type become `{B,C}` atomically
- **AND** any active manual rows for that type would prevent the replacement entirely

### Requirement: Built-in DSH CLI worker and queue
The app MUST maintain a durable file bridge under `StoreRoot/ai-bridge/` (`outbox`, `inbox`, `processed`, `failed`, `superseded`, `dsh-cli`) and an SQLite run ledger. The built-in worker MUST call local DSH CLI in one-shot headless mode, using an app-private DSH_HOME and copied credentials, read-only permission, and parse only the final JSON stdout. The worker MUST process queued runs sequentially, with each UI batch enqueue chunking at most 4 images per DSH job. Availability/status MUST be shown to the user. A run that fails/timeout/invalid result MUST be marked failed with an archived error while other queued runs continue; cancelled/superseded runs MUST not apply stale results.

#### Scenario: Queue survives app restart
- **WHEN** queued run rows and outbox files exist and the app restarts
- **THEN** the worker finds the next queued run without an inbox result and processes it

#### Scenario: Invalid output
- **WHEN** DSH CLI exits non-zero, times out, or prints a result with bad runId/libraryVersion/unknown value
- **THEN** that run is marked failed with the reason
- **AND** its result is not written into tag assignments

### Requirement: AI queue triggers and settings
The settings MUST expose “auto-tag new imports by AI” default **off**; when on, ONLY newly first-seen images are enqueued (no retroactive rescan). The user MUST be able to update one image from the context menu and batch-update selected images. Library changes MUST cancel queued runs created under the old tag library. The UI MUST show queue counts and DSH CLI availability.

#### Scenario: Auto-tag setting off
- **WHEN** images are imported with the default auto-tag setting
- **THEN** no AI outbox job is produced automatically

#### Scenario: Single update respects manual override
- **WHEN** the user updates one image by AI and a type has a manual Override
- **THEN** only non-manual types are written
- **AND** the manual value remains visible with its manual badge

### Requirement: Offline tag job CLI
The app SHALL keep `--export-tag-job <job.json>` and `--apply-tags <result.json>` (optionally `--tag-report <report.json>`) for external/manual AI workflows. Export MUST include the full tag library and image list; apply MUST use the same validation/manual-override rules as the queue and report applied/unknown/skipped counts.

#### Scenario: Export from CLI
- **WHEN** the app is invoked with `--export-tag-job` against a library
- **THEN** a valid job JSON is written and a report states imageCount, typeCount and libraryVersion
- **AND** exit code 0 indicates success

### Requirement: AI run ledger and operational state
`ai_tag_runs` MUST record runId, reason (`single-update`, `batch-update`, `auto-import`, `cli-export`), status (`queued`, `applied`, `failed`, `superseded`, `cancelled`), timestamps, imageCount, appliedCount, skippedManualCount, unknownCount and error text, with `ai_tag_run_images` mapping runs to imageIds. Completed applied runs MUST leave all targeted non-manual types with current active assignments; historical failed attempts may remain in the ledger after retries succeed and MUST NOT be treated as currently queued or missing tags.

#### Scenario: Retry after a transient failed batch
- **WHEN** a batch fails validation and the same images are later enqueued and applied successfully
- **THEN** the old failed run remains as history
- **AND** a new applied run and active current assignments exist for every image
