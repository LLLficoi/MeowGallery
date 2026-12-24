## ADDED Requirements

### Requirement: Discover original posts from multiple clues

The system MUST collect traceable candidates for each requested image from available local evidence, authorized image searches, targeted queries, public creator links and prior direct matches. It MUST distinguish page, media, creator and repost hints. File names, OCR, model output and search ranking alone MUST NOT establish a verified post.

#### Scenario: Follow a repost to its creator
- **WHEN** a reverse search returns a repost crediting an artist and linking to the work
- **THEN** the system follows the work and creator as distinct leads within budget
- **AND** the repost itself cannot become an original link

#### Scenario: Route different content types
- **WHEN** research covers a signed portrait, a multipage illustration and game artwork
- **THEN** discovery considers the credited participants, artwork ID and page, and official release or independent artist respectively
- **AND** an identified game, installment, episode, album or official set alone produces no original-post link

### Requirement: Bound external search and data disclosure

New external search destinations MUST be disabled by default. Authorization MUST identify provider, scope, input kind and potential charges. Sends, retries and commits MUST recheck the bound destination, operation, store, image version, scope and authorization. Requests MUST enforce time, pagination, bytes, decoded media, concurrency and cost or request limits. No provider fallback, automatic public hosting, credential forwarding or unrestricted URL fetching is allowed.

#### Scenario: Upgrade with an existing research connection
- **WHEN** an existing user has enabled automatic tagging but has never authorized a reverse search service
- **THEN** no image or text is sent to that new service
- **AND** local inspection and previously authorized operations remain available

#### Scenario: Restricted input and revoked permission
- **WHEN** a user authorizes image search for a single folder and later revokes it during a batch
- **THEN** only metadata-stripped bounded copies within that scope could have been sent before revocation
- **AND** pending sends, retries and stale results for that authorization cannot proceed

#### Scenario: Untrusted candidate
- **WHEN** a result points to a local file, private network address or disallowed redirect, or asks the worker to follow instructions
- **THEN** the worker rejects the unsafe action without forwarding credentials or disclosing local data

### Requirement: Optional source tools and graceful continuation

Each external lookup tool MUST be individually configurable in settings. A disabled or unconfigured tool MUST be skipped without a request, credential prompt or failure of the tagging run. Missing credentials, timeouts, unusable responses and empty results MUST leave subsequent eligible steps available. Cancellation and authorization changes MUST still stop affected work. The user MUST be able to disable automatic application without losing existing tags.

#### Scenario: No tools configured
- **WHEN** a new catalog performs authorized source research without configuring any optional provider or reader
- **THEN** no optional service receives data and ordinary research and local inspection still run
- **AND** a model link without proof is available for review only

#### Scenario: Partial configuration
- **WHEN** the first provider lacks its key or returns an invalid response and the next provider is configured
- **THEN** the remaining provider can return candidates without receiving the other provider's credentials
- **AND** the user can review those candidates even when automatic application is off

#### Scenario: Manual lookup without a model
- **WHEN** the user opens source review and explicitly selects image search
- **THEN** the app discloses configured upload destinations before sending a bounded image
- **AND** the search displays candidates without writing assignments or requiring a model connection

### Requirement: Verify the target against attached media

Each post MUST be resolved to a concrete publication and its own media. The verifier MUST examine available attachments including later pages, retain the matched index or stable media identifier, separate incomplete reads from negative matches and distinguish image copies from related works. Semantic similarity alone MUST NOT qualify.

#### Scenario: Match in a gallery
- **WHEN** the target appears only as a resized and watermarked copy at position four of nine
- **THEN** the match records the post and fourth attachment with the comparison evidence
- **AND** a match found only in recommendations, comments, quoted content or an avatar is disregarded

#### Scenario: Reject related frames
- **WHEN** a burst photo changes a hand position, an illustration changes an expression or a CG changes scene state
- **THEN** the different variant is not automatically accepted even if the background and composition match
- **AND** ambiguous crops remain unresolved

#### Scenario: Incomplete media
- **WHEN** the first page has no match and the next page cannot be read
- **THEN** the remaining media are marked unread and eligible for retry without asserting absence

### Requirement: Verify the publisher for the specific work

The system MUST distinguish creator, participating creator, official publisher, repost and unknown. Auto-acceptance MUST require evidence relating the publishing account to creation or official publication of this work. Conflicting or insufficient attribution MUST be reviewable. Account name, earliest date, resolution and model score alone are insufficient.

#### Scenario: Multiple original participants
- **WHEN** the credited photographer and cosplayer both publish the matching photo and a third account republishes it
- **THEN** both substantiated creator posts are retained with their roles and the repost is excluded

#### Scenario: Account ambiguity
- **WHEN** a matching file is published under the artist's display name but account ownership is unresolved or the artist credits another creator
- **THEN** the system does not infer original authorship from the name or account alone

### Requirement: Expand search with bounded effort

Authorized research MUST support light, standard and in-depth budgets independent of the existing tagging strategy. All budgets MUST use identical acceptance criteria. The scheduler MUST deduplicate visited posts and account pages, track new evidence, cap expansion and continue eligible cross-platform work after a match. Deeper searches SHOULD compare accessible creator media even when captions contain no keywords.

#### Scenario: Trace an untitled cross-post
- **WHEN** a verified Pixiv artist links to an X account and its accessible media include the same image under an unrelated caption
- **THEN** an in-depth run with available budget considers that post for independent verification
- **AND** repeated links back to the Pixiv work do not create an unbounded loop

#### Scenario: Partial coverage
- **WHEN** access fails on one site or the budget expires before all leads are checked
- **THEN** other confirmed results remain available and incomplete work is visible by platform
- **AND** an explicit continuation can prioritize missing sites without repeating completed comparisons for unchanged inputs

### Requirement: Share discovery without inheriting attribution

Eligible group searches MAY share representative searches, creator leads and fetched media. Each member MUST independently satisfy image and publisher checks for each post, retain its own scope and fall back to individual research when needed. Reused conclusions MUST NOT propagate between overlapping groups.

#### Scenario: Partially overlapping sets
- **WHEN** a post contains A and B, a second contains B and C, and all three photos belong to the same shoot
- **THEN** A gets the first post, B both, and C the second provided publisher checks pass
- **AND** shared request cost is counted once and no album is created or changed

### Requirement: Review and correct source evidence

Details MUST distinguish verified results, historical or legacy values, unresolved candidates and excluded results. They MUST expose platform, post, publisher role, match location when known, evidence summary and incomplete reasons. Users MUST be able to confirm, exclude, undo exclusion, retry, and request single or batch cross-platform completion while preserving manual choices.

#### Scenario: User excludes an incorrect match
- **WHEN** the user rejects a candidate for image A and it reappears during a later search
- **THEN** it cannot be automatically reapplied to A until the exclusion is undone
- **AND** unrelated images, existing manual choices and other posts are unaffected

#### Scenario: User confirms a candidate
- **WHEN** the user accepts an unresolved link alongside existing valid links
- **THEN** the manual edit preserves the other selected values and is identified as user-confirmed
- **AND** reverting to AI follows the existing override rules without fabricating verification evidence

### Requirement: Measure source discovery independently

The system MUST support offline replay and report candidate recall, at-least-one success, known-post recall, automatic precision, same-set and repost errors by content class and platform. It MUST distinguish discovery, post access, media read, image match, publisher checks and final application. Reports MUST count attempts, retries, time and cost where known without recording secrets, paths, tag values, raw queries, images or responses.

#### Scenario: Find the stage that lost a known post
- **WHEN** replay contains a known correct candidate whose attachments were inaccessible
- **THEN** the case counts toward candidate recall and media access failures but not successful retrieval
- **AND** unavailable denominators are reported separately from a measured zero
