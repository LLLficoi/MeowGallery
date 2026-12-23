## ADDED Requirements

### Requirement: Search for cross-posts on all five platforms
Research requesting either source field SHALL require separate targeted queries for Weibo, X, Pixiv, Bilibili and Xiaohongshu even after a match. Other original posts remain eligible.

#### Scenario: Missing site queries
- **WHEN** server tool records do not confirm all five site queries
- **THEN** the official DeepSeek connection SHALL search missing sites using available image-derived keywords and submit relevant candidate links together for comparison
- **AND** explicit source research without usable keywords or with a custom endpoint SHALL request missing searches through the bound research connection
- **AND** the worker SHALL distinguish observed searches from unconfirmed or failed attempts, without storing queries, raw traces or search documents. It MUST NOT forward credentials to a different provider.

#### Scenario: Multiple verified posts
- **WHEN** the model confirms an original post and another post matches locally or in a follow-up
- **THEN** the worker SHALL merge distinct verified links and their in-scope platforms within the tag limits, without adopting unverified search hits or overwriting manual values.

## MODIFIED Requirements

### Requirement: Local source discovery and bounded post confirmation
The app SHALL offer local source inspection without a model connection. Missing metadata, inaccessible streams and unavailable OCR MUST NOT block other sources.

#### Scenario: Offline inspection
- **WHEN** the user opens local source inspection
- **THEN** the app SHALL read the download name, Zone.Identifier referrer and host, embedded author, copyright and source fields, and local Windows OCR without contacting the network or writing to the original file
- **AND** the user MAY explicitly compare a supported candidate to the remote post without invoking an AI model.

#### Scenario: Scoped research
- **WHEN** a request covers other tags along with original posts
- **THEN** the direct worker SHALL include the requested source fields in that same model call. A local match MUST NOT end online source research early, even when only source fields are requested.
- **AND** local checks SHALL use bounded fixed endpoints for X and Pixiv without redirects, deduplicate hints, skip OCR after success and reuse recent successful comparisons for the same file version and post
- **AND** raw metadata, OCR text, URL queries and local paths MUST NOT be forwarded as model hints. Names alone cannot confirm a post.
