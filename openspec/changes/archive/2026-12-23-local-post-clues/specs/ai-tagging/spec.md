## ADDED Requirements

### Requirement: Local source discovery and bounded post confirmation
The app SHALL offer local source inspection without a model connection. Recognized post URLs remain candidates until their media matches the current file. Missing metadata, inaccessible streams and unavailable OCR MUST NOT block other sources.

#### Scenario: Offline inspection
- **WHEN** the user opens local source inspection
- **THEN** the app SHALL read the download name, Zone.Identifier referrer and host, embedded author, copyright and source fields, and local Windows OCR without contacting the network or writing to the original file
- **AND** the user MAY explicitly compare a supported candidate to the remote post without invoking an AI model.

#### Scenario: Scoped research
- **WHEN** an original post is requested
- **THEN** the worker SHALL try local post candidates before model candidates, skip OCR after success, deduplicate repeated hints, bound checks and reuse recent successful comparisons for the same file version and post
- **AND** raw metadata, OCR text, URL queries and local paths MUST NOT be forwarded as model hints. Names alone cannot confirm a post.
