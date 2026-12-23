## MODIFIED Requirements

### Requirement: Verify original posts against individual images
Built-in research and DSH SHALL ask the model to compare the supplied image with original post media. A direct HTTP(S) post URL with model confidence from 0.90 through 1.00 MAY be accepted without a second local media match, including on platforms without a local verifier. Manual overrides, unrelated scopes, offline imports and official CG links retain their existing semantics.

#### Scenario: High confidence source
- **WHEN** the model returns a high-confidence original post after comparing the image
- **THEN** the worker SHALL keep its confidence and record AI acceptance separately from file or visual matches, without fetching the model URL
- **AND** the worker SHALL derive an in-scope platform from a recognized post host or retain high-confidence model platform values for other hosts.

#### Scenario: Insufficient confidence
- **WHEN** no eligible high-confidence URL is returned
- **THEN** the worker SHALL try supported local verification and retain unresolved candidates for review if no post matches
- **AND** a separately requested platform MAY stand on high-confidence model evidence without a confirmed URL.

#### Scenario: Recover a bound inbox offline
- **WHEN** a research or DSH result is restored
- **THEN** the queue SHALL require corresponding worker evidence and recheck the AI threshold before accepting a link, without network access. A subsequent accepted result SHALL clear review marks.

### Requirement: Local source discovery and bounded post confirmation
The app SHALL offer local source inspection without a model connection. Missing metadata, inaccessible streams and unavailable OCR MUST NOT block other sources.

#### Scenario: Offline inspection
- **WHEN** the user opens local source inspection
- **THEN** the app SHALL read the download name, Zone.Identifier referrer and host, embedded author, copyright and source fields, and local Windows OCR without contacting the network or writing to the original file
- **AND** the user MAY explicitly compare a supported candidate to the remote post without invoking an AI model.

#### Scenario: Scoped research
- **WHEN** a request covers other tags along with original posts
- **THEN** the direct worker SHALL include the requested source fields in that same model call. For requests limited to source links and their platforms, it MAY avoid a model call on a local match.
- **AND** local checks SHALL use bounded fixed endpoints for X and Pixiv without redirects, deduplicate hints, skip OCR after success and reuse recent successful comparisons for the same file version and post
- **AND** raw metadata, OCR text, URL queries and local paths MUST NOT be forwarded as model hints. Names alone cannot confirm a post.
