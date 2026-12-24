## MODIFIED Requirements

### Requirement: Verify original posts against individual images

Built-in research and DSH SHALL request media comparison and treat model output as leads. Automatic acceptance MUST require bound evidence of a concrete HTTP(S) post, a matching attachment for this image version, a verified original publisher and no conflicting evidence. Prior direct verification MAY be reused for unchanged inputs. Manual overrides, unrelated scopes, offline CLI imports and official CG links retain their existing semantics.

#### Scenario: High confidence source
- **WHEN** the model returns a direct post with confidence 1.00 but the attachment or publisher cannot be verified
- **THEN** the worker retains the unresolved candidate for review without auto-applying the URL or platform
- **AND** only supported bounded checks may fetch a candidate

#### Scenario: Insufficient confidence
- **WHEN** no eligible high-confidence URL is returned
- **THEN** the worker still tries available local and authorized verification and retains unresolved candidates
- **AND** a directly verified post can qualify independently of model score, but a predicted platform alone cannot

#### Scenario: Recover a bound inbox offline
- **WHEN** a research or DSH result is restored
- **THEN** the queue rechecks the bound image, post, operation, scope and verification evidence without network access
- **AND** missing or stale proof cannot establish a new automatic link and accepting a candidate clears only its resolved review mark

### Requirement: Local source discovery and bounded post confirmation

The app SHALL offer local source inspection without a model connection. Missing metadata, inaccessible streams and unavailable OCR MUST NOT block other sources. Discovery adapters MUST enforce platform-specific access and media limits.

#### Scenario: Offline inspection
- **WHEN** the user opens local source inspection
- **THEN** the app reads the download name, Zone.Identifier referrer and host, embedded author, copyright and source fields, and available local Windows OCR without contacting the network or writing to the original file
- **AND** the user may explicitly compare a supported candidate to the remote post without invoking an AI model

#### Scenario: Scoped research
- **WHEN** a request covers other tags along with original posts
- **THEN** the direct worker includes the requested source fields in that same model call, and a local match does not end authorized online research early even for source-only requests
- **AND** local checks use bounded fixed endpoints for X and Pixiv without redirects, deduplicate hints, skip redundant OCR after success and reuse recent successful comparisons for the same file version and post
- **AND** other supported platforms use authorized bounded adapters, and raw metadata, OCR text, URL queries and local paths are never forwarded as model hints. Names alone cannot confirm a post.

### Requirement: Pixiv downloads with titles

The shared filename parser SHALL recognize a Pixiv artwork ID and zero-based page followed by a hyphen and a nonempty title, including filenames with a duplicate number. The title MUST NOT become part of the post URL. The normal publisher and image requirements MUST apply.

#### Scenario: No model link for a titled download
- **WHEN** research requests both source fields for `12345678_p0-Title(1).jpg` and the model returns no URL
- **THEN** local verification compares page zero of artwork `12345678` and supplies the canonical artwork URL and Pixiv platform on a match with verified publisher
- **AND** the filename alone cannot establish a match

### Requirement: Search for cross-posts on all five platforms

Research requesting either source field SHALL schedule separate targeted queries for Weibo, X, Pixiv, Bilibili and Xiaohongshu even after a match. Other original posts remain eligible. Unavailable or restricted searches MUST be reported without treating them as confirmed misses.

#### Scenario: Missing site queries
- **WHEN** server tool records do not confirm all five site queries
- **THEN** the official DeepSeek connection searches missing sites using available image-derived keywords and submits relevant candidates for comparison within authorized limits
- **AND** explicit research without usable keywords or with a custom endpoint requests missing searches through the bound research connection
- **AND** the worker distinguishes observed, unconfirmed, blocked, failed and unattempted searches without storing queries, raw traces or search documents or forwarding credentials to a different provider

#### Scenario: Multiple verified posts
- **WHEN** several distinct posts satisfy the image and publisher checks across discovery rounds
- **THEN** the worker merges their canonical links and in-scope platforms within the tag limits without adopting unverified hits or overwriting manual values
- **AND** it retains multiple qualifying posts on the same platform and deduplicates URL variants of one post

## ADDED Requirements

### Requirement: Project source evidence into scoped AI tags

The app MUST derive new AI `source_url` and `source_platform` positives only from the same selected verified records and only for requested fields. The queue MUST validate candidate identity and bound proof, then apply each complete set under existing validation, expiry, stored AI source, manual override and transaction rules. Empty sets use the existing none representation. Incomplete searches MUST preserve prior verified and protected values.

#### Scenario: Platform only
- **WHEN** only `source_platform` is requested and the system verifies a post on X
- **THEN** the platform can be applied without changing `source_url`, official CG or unrelated assignments
- **AND** URL-only research likewise leaves the platform assignment untouched

#### Scenario: More results than tag slots
- **WHEN** 17 distinct posts qualify for both fields
- **THEN** all records are available in details and at most 16 links are selected deterministically with platform coverage prioritized
- **AND** the projected platform set equals the distinct platforms of those links before manual overrides

#### Scenario: Retry after a blocked lookup
- **WHEN** a second platform is unavailable during completion and one verified link already exists
- **THEN** the existing link remains and the blocked platform can be retried
- **AND** neither a model-supplied none nor a partial lookup clears the earlier proof

#### Scenario: Preserve manual and legacy values
- **WHEN** an active manual override or an unresolved previous AI link exists
- **THEN** automatic verification cannot overwrite a manual choice or silently discard the legacy link
- **AND** explicit re-verification presents unresolved legacy differences for user review without counting them as newly verified posts
