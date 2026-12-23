# Smart Set Research Delta

## ADDED Requirements

### Requirement: Explicit Smart batch acceleration
The system SHALL offer optional set-based acceleration within Smart batch tagging. It MUST disclose the bound visual and research destinations, extra comparison pages, reference scope, request limits and possible charges before activation. It MUST NOT implicitly enable acceleration, source research or uploads of additional album members. Quick, Deep, single-stage refreshes, DSH and offline jobs MUST retain their existing behavior.

#### Scenario: Selected photos have references outside the batch
- **WHEN** the user authorizes a Smart batch but declines additional reference uploads
- **THEN** no out-of-scope reference is uploaded or targeted for tagging
- **AND** the batch can continue with local evidence and authorized inputs

#### Scenario: An upload destination changes
- **WHEN** a queued visual profile keeps its ID but its endpoint, adapter or model changes
- **THEN** neither screening nor comparison sends any image to the changed destination
- **AND** unrelated eligible batches continue even if the original connection is missing or paused

#### Scenario: No eligible targets
- **WHEN** all requested types are current during fill or protected by manual overrides including none
- **THEN** no preclassification, comparison, visual or research request is sent

### Requirement: Type screening without completed tags
Smart MUST screen images without waiting for full tags, research or review. It SHALL prefer active content values and respect manual exclusions. When necessary it MAY use bounded, low-resolution visual pages for provisional types, work hints and composition. Formal tagging runs MUST remain single-image. Provisional cues MUST NOT populate assignments or the exact-file cache.

#### Scenario: Screen a page of thumbnails
- **WHEN** the worker needs provisional content types
- **THEN** it sends only metadata-free thumbnails with temporary numbered slots and instructions to the authorized visual profile
- **AND** it omits search tools, thinking parameters, file identifiers, local tags and URLs

#### Scenario: An untagged batch
- **WHEN** untagged photos enter an accelerated batch with no albums
- **THEN** the worker can screen them before any full recognition result exists
- **AND** malformed or ambiguous slots cannot cause tag reuse and affected photos continue individually

#### Scenario: Content is already known
- **WHEN** all eligible images have usable current content values
- **THEN** the worker skips the classification upload and can start matching immediately
- **AND** a later contradictory visual result excludes the affected member from reuse without restarting screening

### Requirement: Temporary grouping independent of album review
Smart SHALL apply the content-specific album membership rules and existing-album reference limits. It MUST check compatible existing albums before grouping unmatched photos. It MUST keep temporary groups batch-local, deduplicate members and resolve ambiguous matches conservatively. It MUST NOT initiate formal discovery, create pending suggestions, change albums or require user review to complete tagging.

#### Scenario: Mixed image kinds
- **WHEN** a batch includes cosplay shots, illustrations, screenshots, CG, comics and unrelated images
- **THEN** only same-session portraits or cosplay, composition-preserving illustration variants, screenshots of one game, verified official CG sets and pages of one comic work can form their respective groups
- **AND** a new composition of the same illustrated character and unsupported kinds are processed independently

#### Scenario: Overlap and later rejection
- **WHEN** AB and BC overlap and the user later dismisses an independent suggestion to append C to an album
- **THEN** B has one tagging operation and overlap alone never licenses sharing A's evidence with C
- **AND** tagging completes without waiting for review and dismissal changes neither the album nor committed tags

### Requirement: Conditional representative research
Smart MUST commit each eligible visual stage independently before that image participates in research. Existing identity recheck, source opt-in and write protection rules MUST apply. For a high-confidence group Smart SHOULD research a clear representative once for shared fields within its own authorized targets. It MUST verify each recipient against its own evidence before reuse, then request only its unresolved eligible fields.

#### Scenario: Shared research with different permissions
- **WHEN** A and B require the same work verification, C has a manual IP and only B needs a source check
- **THEN** verified research on A may satisfy B's IP only after B is confirmed to depict the same work
- **AND** A's request excludes B's source target, B retains its own source check and C's IP remains untouched

#### Scenario: A different member finishes first
- **WHEN** the comparison model recommends B but A completes visual recognition first
- **THEN** A may wait for B without occupying a worker slot
- **AND** if B has no eligible research or no verified positive result, A can run its own check

#### Scenario: No Smart research trigger
- **WHEN** no member meets an identity recheck condition and source options are off
- **THEN** no representative or individual research request is made

#### Scenario: Formal visual recognition fails for one member
- **WHEN** the provisional classification succeeded but a required individual visual stage fails
- **THEN** that image cannot receive shared results or start research until its visual stage succeeds
- **AND** other members may continue without waiting for the failed image

### Requirement: Per-image limits on shared evidence
Reuse MUST require the same work for IP, high-confidence same-person evidence for Coser, common provenance for platform and the same verified post for original URL. Character, clothing and accessory hints MUST be checked per image. Pose, close-up, scene and rating MUST be determined independently. Sharing MUST respect manual values, requested fields and per-image inbox validation.

#### Scenario: An image participates in another group
- **WHEN** a later batch encounters a member with previously reused evidence
- **THEN** the worker distinguishes direct results from reused fields and cannot relay inherited evidence to another group

#### Scenario: One work with changing subjects
- **WHEN** two screenshots of the same game show different characters, outfits and scenes
- **THEN** their eligible work identity can be shared while each retains its own characters, clothing and scene

#### Scenario: Two single-person cosplay portraits
- **WHEN** each image shows one cosplayer and the same backdrop
- **THEN** the worker MUST NOT infer a common performer from subject counts or a shared shoot
- **AND** group evidence cannot be relayed to a third image through overlapping comparisons

#### Scenario: Same shoot on different posts
- **WHEN** two cosplay shots have verified common platform evidence but different posts and only one clearly identifies the performer
- **THEN** neither the post URL nor the performer's identity transfers to the other photo
- **AND** each image retains its own pose, framing and rating

### Requirement: Official CG verification before reuse
Unverified CG neighbors MUST remain a local candidate pool. Only an eligible, authorized Smart source check MAY research a representative to locate a publisher-controlled release page explicitly listing the set. Every accepted member MUST have evidence for the same canonical official_cg_url under the album membership rules, from an active manual link or verified research with confidence at least 0.90. Shared game, platform, ordinary post or visual similarity alone MUST NOT establish membership.

#### Scenario: Only part of a candidate pool is verified
- **WHEN** the representative's official set page confirms A and B but cannot establish C
- **THEN** only A and B qualify for reuse and C receives no inherited release URL
- **AND** if no common official set page is verified all candidates remain independent

#### Scenario: The first CG has a high-confidence URL
- **WHEN** A's research returns a release URL at confidence 0.95 and B has no verified link
- **THEN** B MUST retain its own authorized official_cg_url check even when the art is visually similar
- **AND** no official URL is copied from A to B

#### Scenario: No source permission
- **WHEN** no qualifying links exist and Smart source URL research is disabled
- **THEN** matching does not initiate a search or form a CG group
- **AND** standalone album discovery remains search-free

### Requirement: Bounded fallback to individual Smart processing
The scheduler MUST bound preparation and representative waits, release capacity while waiting and let unrelated work progress. Failures or missing evidence MUST return affected members to ordinary Smart processing without recursive grouping. Sends, retries and commits MUST recheck operation, store, file signature, library, profile and scope. Fallback MUST respect cancellation, authentication pauses and supersession.

#### Scenario: Representative fails at concurrency one
- **WHEN** a representative fails after other members have committed visual results and only one request slot is configured
- **THEN** waiting members can research their remaining eligible fields independently without repeating completed stages or waiting on each other
- **AND** the failed representative follows ordinary stage retry rules

#### Scenario: Interrupted representative write-back
- **WHEN** the app stops after the representative commits but before waiting members are released
- **THEN** recovery releases their unfinished checks without repeating applied stages

#### Scenario: A member is superseded or edited
- **WHEN** a member is replaced, cancelled or manually edited while representative evidence is in flight
- **THEN** stale work cannot upload or write to the replacement and protected fields cannot be changed
- **AND** after restart only current unfinished authorized work may resume

### Requirement: Observable set acceleration costs
Batch reporting MUST distinguish images, screening, comparison, individual visual requests, actual research, verified reuse, fallbacks and retries.

#### Scenario: A rate-limited screening page
- **WHEN** a screening attempt and its two retries all return 429
- **THEN** the batch reports three screening requests and two retries and does not replay the whole batch
- **AND** every retry checks profile binding, active operation, scope and image version before upload

#### Scenario: Measure actual requests
- **WHEN** six members with one common research target are resolved by one representative request with no retries
- **THEN** the batch reports six images, one research request and five verified reuses
- **AND** all preparation and visual requests are counted separately
