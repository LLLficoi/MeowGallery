# AI Tagging Delta

## ADDED Requirements

### Requirement: Built-in image tagging harness
The built-in API harness MUST work without installing, probing or launching DSH. It MUST resolve the image by ID, apply orientation correction, bound the longest edge to 1600 pixels and encode a derived JPEG without original metadata. Only the derived image, request rules, required identifiers and requested type definitions MAY be submitted. Local paths, file names, existing values and raw job files MUST NOT be sent. A generic vision adapter MUST use Bearer authentication and non-streaming Chat Completions with text and a JPEG data URL, without vendor-specific thinking, search tools or image detail parameters. No model output may trigger local commands or arbitrary URL retrieval by the app.

#### Scenario: Use a compatible vision endpoint
- **WHEN** a configured compatible model processes a photo on a computer with no DSH installation
- **THEN** the app posts the derived JPEG and bounded task to the configured API root plus /chat/completions
- **AND** the local original remains unchanged and only the existing inbox path can deliver results

### Requirement: Scope of API results
The harness MUST derive a target set from the current library, mode and active manual overrides at enqueue. Visual mode MUST request closed types and the open ip and character types only. Research mode MUST request all eligible types. Empty scopes MUST be skipped. A successful API response MUST contain exactly one item for the requested image, matching schemaVersion 1, runId and libraryVersion, exactly the requested types, valid per-type selections and finite confidence in [0,1]. Submission and queue polling MUST enforce the scope. An unrequested type MUST NOT receive a synthesized none or lose an active assignment. Existing expiry and manual protections still apply.

#### Scenario: Preserve previous research
- **WHEN** an image has a manual IP, a valid AI source URL and an AI outfit and receives a visual refresh
- **THEN** the active IP and source URL remain unchanged and the outfit can be updated

#### Scenario: Incomplete or excessive result
- **WHEN** a model omits a requested type, returns an extra type or returns invalid confidence
- **THEN** the run fails without any tag changes

### Requirement: Bind queued requests to their original destination
A locally enqueued job MUST carry non-secret execution information in its outbox document including engine, connection ID when applicable, adapter, destination fingerprint, model, mode, prompt version and target scope. Offline CLI exports MUST retain the existing v1 contract. An unbound legacy job without an inbox MUST wait for explicit destination selection or resubmission. A mismatched or blocked job MUST remain queued without preventing matching eligible work. No automatic provider fallback is permitted. Completed inbox results MUST still be processed without network access.

#### Scenario: Switch connections with a backlog
- **WHEN** queued work for connection A exists and the user selects B
- **THEN** unsent A tasks stay queued and never go to B unless explicitly resubmitted
- **AND** B tasks may proceed while A is inactive

#### Scenario: Restart with a pending local result
- **WHEN** a matching valid inbox result exists on a computer without the provider key
- **THEN** the normal validation and write-back path applies it without sending a second request

### Requirement: Connection test and recovery
The UI MUST offer an explicit, potentially billable synthetic image test, report authentication, image, timeout and response errors, and distinguish configuration from test success. The test MUST NOT use gallery images or the queue. Missing credentials or HTTP 401/403 MUST pause the affected connection with an actionable message, without repeated polling requests or marking its backlog failed. The user MUST be able to save and resume pending tasks or keep them paused across restart. Other terminal failures MUST be isolated to the affected run. HTTP 429 retries MUST be bounded to two retries per processing attempt. Diagnostics MUST exclude secrets, raw responses and image payloads.

#### Scenario: Test and save a new key
- **WHEN** a user types a key and tests the connection
- **THEN** only the synthetic image and test instructions are sent, and the user can save the tested key without retyping it
- **AND** a changed draft MUST NOT display an older test result

#### Scenario: Save without resuming
- **WHEN** a connection has pending local work and the user saves a key without choosing to resume
- **THEN** the app MUST retain the pause across restart or report a persistence failure without enabling the new credential
- **AND** unreadable pause state MUST block uploads and unchanged pauses MUST NOT cause repeated disk writes

#### Scenario: Malformed documents
- **WHEN** a queued job has null images or a built-in response omits schemaVersion
- **THEN** the affected run MUST fail without blocking subsequent work or applying tags

#### Scenario: Authentication rejected mid-batch
- **WHEN** a service responds with HTTP 401
- **THEN** the affected job and subsequent jobs on this connection remain queued until resumed
- **AND** the failing response is not copied into a user-visible or persisted error

## MODIFIED Requirements

### Requirement: AI queue triggers and settings
The settings MUST expose auto-tagging of new imports, default off. Only newly first-seen images may be auto-enqueued. Disabling it MUST cancel pending auto-import tasks. Single-image and selected batch updates MUST remain available. Library changes MUST cancel queued runs created under the old library. The UI MUST show counts, the actual active engine, API destination, mode and credential or availability state as applicable. Confirmation messages MUST describe the selected processor and upload behavior.

#### Scenario: Auto-tag setting off
- **WHEN** images are imported with the default setting
- **THEN** no automatic outbox job is produced

#### Scenario: Single update respects manual override
- **WHEN** the user updates one image by AI and a type has a manual Override
- **THEN** only non-manual target types are updated
- **AND** the manual value remains visible with its manual badge

### Requirement: AI run ledger and operational state
ai_tag_runs MUST retain runId, reason (single-update, batch-update, auto-import, cli-export), status (queued, applied, failed, superseded, cancelled), timestamps, imageCount, appliedCount, skippedManualCount, unknownCount and error text, with ai_tag_run_images mapping runs to imageIds. Waiting for credentials or a matching connection MUST use queued. Applied runs MUST cover the requested non-manual scope. Prior failures MUST remain history and MUST NOT count as queued or missing tags after a successful retry.

#### Scenario: Retry after a transient failed batch
- **WHEN** a failed image is resubmitted and applied successfully
- **THEN** the failed run remains historical and the new applied run covers its own target scope

### Requirement: Direct DeepSeek research worker
The built-in harness SHALL include a DeepSeek research adapter compatible with old deepseek-api settings. For each image it MUST send a decoded, orientation-corrected, bounded JPEG as an image_url data URL in the user message, declare server-side deepseek_web_search and deepseek_read_url tools, enable thinking, and default to high reasoning effort and deepseek-flash. It MUST authenticate with a local Bearer key or the permitted DEEPSEEK_API_KEY fallback. Missing credentials MUST pause delivery without disclosure or failure of pending jobs.

#### Scenario: Research request carries real image and server tools
- **WHEN** the research preset processes a job with configured credentials
- **THEN** the request goes to the configured root plus /chat/completions with the JPEG, enabled thinking and both research tools
- **AND** only the Authorization header carries the key

#### Scenario: Missing key
- **WHEN** no permitted credential resolves for the selected research preset
- **THEN** no request is sent and the queue displays a waiting state

### Requirement: DeepSeek research result handling
The adapter MUST require choices[0].finish_reason equal to stop and string final content, extract one JSON object, validate schemaVersion 1 and matching runId/libraryVersion and process each image separately. A confirmed legacy multi-image job MUST merge all valid items into one TaggingResultDocument before inbox delivery. PollAndApplyAsync MUST remain authoritative for validation, manual Override, expiry, ledger and atomic assignment write-back. Except for authentication pauses and bounded rate-limit retries, HTTP, non-stop, parse or invalid-result failures MUST fail the run with a sanitized diagnostic and no partial changes.

#### Scenario: Successful research round-trip
- **WHEN** the API produces valid research results for all requested types
- **THEN** normal inbox processing applies them while preserving any manual rows added during inference

#### Scenario: Provider failure
- **WHEN** a final response is truncated or invalid
- **THEN** the run fails with no assignments applied

### Requirement: Research batch sizing and engine selection
New installations MUST start with builtin-api configuration and no automatic uploads. Existing explicit dsh-cli selections MUST remain available. The old deepseek-api engine MUST map to the built-in research preset. Unknown engines MUST wait for user selection. API runs MUST contain at most one image for new UI submissions and DSH CLI runs at most four. Switching settings MUST stop the old worker before starting the selected worker. The status area MUST identify the selected worker and availability.

#### Scenario: Engine switch
- **WHEN** the user selects an API profile and saves
- **THEN** settings persist and the new worker handles matching API tasks only
- **AND** switching back to DSH CLI restores its original batch size and processing behavior
