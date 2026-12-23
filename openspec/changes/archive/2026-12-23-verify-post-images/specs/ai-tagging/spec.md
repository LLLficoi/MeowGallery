## ADDED Requirements

### Requirement: Verify original posts against individual images
Built-in research workers and DSH MUST treat source_url as candidates. For an in-scope original URL the app SHALL prefer a recognized local X or Pixiv download name, then check model candidates. Only matching media may become positive links. Manual overrides, unrelated scopes, offline imports and official CG links retain their existing semantics.

#### Scenario: Filename identifies a matching post
- **WHEN** an X or Pixiv filename points to media with equal SHA-256 or a close visual match
- **THEN** the direct API worker SHALL omit resolved source fields from model input and restore them within the original scope, without sending file names or paths to that API
- **AND** metadata lookups SHALL use public IDs only on fixed endpoints (FxTwitter for X and Pixiv for artworks), with bounded HTTPS media reads and no redirects.

#### Scenario: Similar subject or missing evidence
- **WHEN** a different composition, unsupported platform, timeout or unavailable post prevents verification
- **THEN** the worker MUST withhold the unverified link regardless of confidence, retain a local review marker for unresolved candidates and allow other requested labels to complete
- **AND** the UI SHALL disclose network destinations and support selecting suspicious historical AI links for user-triggered review without rewriting them on startup.

#### Scenario: Recover a bound inbox offline
- **WHEN** a research or DSH result is restored without matching source check records
- **THEN** the queue SHALL quarantine unverified links without accessing the network, commit review marks alongside the tags and clear them on subsequent verified writeback.
