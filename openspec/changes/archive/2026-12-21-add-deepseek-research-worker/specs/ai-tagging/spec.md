## ADDED Requirements

### Requirement: Direct DeepSeek research worker
The system SHALL provide a selectable `deepseek-api` AI tagging engine implemented by a direct DeepSeek Chat Completions research worker. For each image it MUST send the decoded, orientation-corrected, bounded JPEG image as an `image_url` data URL in the user message, declare server-side `deepseek_web_search` and `deepseek_read_url` tools, enable thinking, and default reasoning effort to high with model `deepseek-flash`. The worker MUST authenticate with `Authorization: Bearer <key>` using a locally configured API key or `DEEPSEEK_API_KEY`; missing keys MUST produce an actionable unavailable status and failed runs without leaking secrets.

#### Scenario: Research request carries real image and server tools
- **WHEN** a run is processed with the `deepseek-api` engine and a configured key
- **THEN** the HTTP request goes to `{baseUrl}/chat/completions`
- **AND** its body has `model=deepseek-flash`, a JPEG `data:image/jpeg;base64,...` image content block, `thinking.type=enabled`, and tools `deepseek_web_search` and `deepseek_read_url`
- **AND** the Authorization header contains the key while logs/errors never expose it

#### Scenario: Missing key
- **WHEN** the selected engine is `deepseek-api` but neither settings nor environment provides a key
- **THEN** the worker reports API key missing/unavailable and does not send a request

### Requirement: DeepSeek research result handling
The worker MUST require `choices[0].finish_reason == "stop"` and a string final content, extract the single raw JSON object, validate `schemaVersion=1` and matching runId/libraryVersion, process each job image separately, merge valid image items into one `TaggingResultDocument`, and write it to the existing AI inbox. Queue polling MUST remain the authority for tag validation, manual Override, expiry, ledger and atomic SQLite writeback. Non-stop/HTTP/parse/invalid-result failures MUST mark the run failed with a bounded diagnostic and MUST NOT apply partial results.

#### Scenario: Successful research round-trip
- **WHEN** the API returns a valid result JSON with closed and open values (including IP/character/coser/source fields)
- **THEN** the worker writes the inbox and `PollAndApplyAsync` applies active tags through the existing override/validation path
- **AND** a manual value of that image/type remains unchanged

#### Scenario: Provider failure
- **WHEN** the API returns HTTP 401, a non-stop finish reason, or invalid JSON
- **THEN** the worker marks the queued run failed with an error message and writes no assignments

### Requirement: Research batch sizing and engine selection
`AiTaggingEngine` MUST accept `dsh-cli` (existing) and `deepseek-api` (new); absence/unknown values fall back to `dsh-cli`. When `deepseek-api` is active, UI/AI enqueue MUST chunk at most one image per run so each image receives its own deep-search budget; the existing DSH CLI path continues using up to four images per run. The status area MUST show the active worker type and availability.

#### Scenario: Engine switch
- **WHEN** the user switches the engine in storage/AI settings and saves
- **THEN** settings persist and the queue/worker restarts with the selected worker
- **AND** switching back to DSH CLI restores the prior behavior

### Requirement: DeepSeek research prompt
The direct worker prompt MUST tell the model to actively use `deepseek_web_search` with image/deep search to identify IP/character/coser/source instead of stopping after one text query, use `deepseek_read_url` on promising candidate pages, emit official IP names and common abbreviations as separate values, identify cosplayed characters and only separately attributable cosers, prefer 微博/X/Pixiv for source_platform, restrict source_url to verified directly-locatable original posts, return none when inconclusive without fabricating, and finish with only one raw JSON object in the existing result schema.

#### Scenario: Inconclusive identity
- **WHEN** deep image search and candidate pages do not confirm an IP or original URL
- **THEN** the model returns the open type's none key instead of guessing or fabricating a link
