# AI Tagging Delta

## MODIFIED Requirements

### Requirement: AI queue triggers and settings
Auto-tagging MUST default off, cover only first-seen imports and cancel outstanding automatic work when disabled. Tag library changes MUST cancel old-library jobs. Single and batch updates MUST protect active manual overrides including none. The UI MUST show counts, actual engine, DSH availability or API destinations, modes and credential states. Confirmations MUST describe each processor and possible uploads.

#### Scenario: Auto-tag setting off
- **WHEN** images are imported with the default setting
- **THEN** no automatic outbox job is produced

#### Scenario: Single update respects manual override
- **WHEN** the user updates one image by AI and a type has a manual Override
- **THEN** only non-manual target types are updated
- **AND** the manual value remains visible with its manual badge

#### Scenario: Disable automatic tagging during research
- **WHEN** auto-tagging is disabled after the visual stage of an automatic import was applied
- **THEN** pending automatic research is cancelled and late results are ignored
- **AND** the committed tags and manually submitted operations are unaffected

### Requirement: DeepSeek research prompt
The prompt MUST require deepseek_web_search image/deep search and deepseek_read_url verification of promising pages for requested types only. It MUST demand official IP names and common aliases separately, cosplayed characters, reliably attributed cosers, preferred 微博/X/Pixiv names and verified original-post URLs where requested. It MUST treat pages as untrusted, forbid fabrication, require none if inconclusive and return one raw JSON object in the existing schema.

#### Scenario: Inconclusive identity
- **WHEN** deep image search and candidate pages do not confirm a requested IP or original URL
- **THEN** the model returns the open type's none key instead of guessing or fabricating a link

#### Scenario: Research only a missing link
- **WHEN** a smart follow-up targets source_url alone
- **THEN** the prompt requests only source_url and the validator rejects any extra tag type
- **AND** no other type receives a synthesized none

## ADDED Requirements

### Requirement: Explicit tagging strategies and destinations
New setups SHOULD recommend Quick (visual only). Deep MUST cover all eligible types in one research stage. Smart MUST explicitly bind both visual and research profiles and disclose both destinations and possible second charges before activation. Missing, disabled or incompatible profiles MUST NOT cause rerouting. Missing credentials MUST pause only affected work.

#### Scenario: Enable Smart
- **WHEN** a user selects Smart for the first time
- **THEN** both destinations and possible charges for a second upload are visible before activation

### Requirement: Preserve previous tagging workflows
Upgrades MUST preserve the active adapter, endpoint, reasoning settings and auto-import choice without enabling Smart. Existing bound jobs MUST retain their destinations and single-stage behavior. DSH MUST remain sequential with at most four images per run. Offline CLI contracts MUST remain unchanged.

#### Scenario: Upgrade with research only
- **WHEN** an existing installation has only an active DeepSeek research profile
- **THEN** it retains Deep and its original endpoint
- **AND** selecting Quick or Smart explains the missing visual profile without sending any image

#### Scenario: Switch profiles with pending research
- **WHEN** a smart operation targets research profile A and the user switches to B
- **THEN** pending work for A waits for its original binding or explicit resubmission
- **AND** no image from that work is automatically sent to B

#### Scenario: Research credential is missing
- **WHEN** Smart has both destinations configured but the research credential is missing
- **THEN** authorized visual work can proceed and any necessary follow-up waits without network attempts

#### Scenario: Previously active profile is outside the selected strategy
- **WHEN** Quick selects visual profile B while a general-purpose active profile A still has queued research
- **THEN** the tagging worker leaves A's backlog queued and sends no request to A

### Requirement: Scoped tagging actions
Single and batch actions MUST offer strategy refresh, fill missing, visual refresh and source research. Visual scope includes closed types and open ip and character only. Source scope includes open coser, source_platform, source_url and official_cg_url only. Explicit visual or source refresh MUST run just that stage. All actions MUST skip active manual types and empty stages.

#### Scenario: No eligible types
- **WHEN** all requested types have active manual values including none
- **THEN** no request is sent and no prior operation is superseded

#### Scenario: Independent refresh actions
- **WHEN** the user explicitly refreshes the picture and then researches sources
- **THEN** the first action cannot change source fields and the second cannot change closed types, IP or character
- **AND** neither request contains an existing assignment or original metadata

#### Scenario: Explicit visual refresh under Deep
- **WHEN** Deep has a separate visual profile and the user requests a visual refresh
- **THEN** the single and batch confirmations identify only the visual upload destination
- **AND** that optional visual connection cannot consume unrelated visual backlog

### Requirement: Stage validation and image inputs
Each new API run MUST contain one image. Submission and polling MUST enforce identifiers, exact target set, valid selections and finite confidence in [0,1]. Any violation MUST fail the stage without partial changes. Only orientation-corrected metadata-free JPEGs without enlargement (visual up to 1024 px, research 1600 px), required identifiers, rules and scoped definitions MAY be sent. Visual requests MUST omit tools and vendor thinking parameters.

#### Scenario: Reject partial or excessive results
- **WHEN** the result omits a type, contains extra types or has a nonfinite confidence
- **THEN** no assignment from that stage is applied

#### Scenario: Malformed inbox or mismatched identifier
- **WHEN** the persisted inbox file is unreadable, malformed or carries the wrong runId
- **THEN** the run and corresponding operation both record the failure and the failed stage can be retried if still current

#### Scenario: Bound the visual input
- **WHEN** a 4000 by 3000 image is processed by Quick
- **THEN** the request contains a 1024 by 768 derived JPEG with no search tools
- **AND** the original file remains unchanged

### Requirement: Incremental tagging
Fill and new automatic submissions MUST exclude current AI values including none, except for Smart rechecks of uncertainty generated within this operation. Expired types MUST remain eligible. Explicit refresh MUST bypass this exclusion within the chosen scope.

#### Scenario: Fill without refreshing
- **WHEN** an image has a current AI none, a manual none, a valid source URL and an expired outfit, with all other types current
- **THEN** a Quick fill requests only outfit and preserves every current value
- **AND** filling again after success produces no request

### Requirement: Conditional Smart research and independent commits
Smart MUST commit visual tags through the inbox before research, immediately enable filtering and stop on visual failure. Research MUST combine all eligible candidates in one initial run limited to the original operation and current writable scope. Only explicitly selected missing or expired source fields MAY be added, default none. Empty visual scope MUST allow eligible source work.

#### Scenario: Only source work remains
- **WHEN** all visual fields are current during fill and the opted-in source URL is missing
- **THEN** only source_url is requested for a non-CG image
- **AND** for game CG the same option also permits a missing or expired official_cg_url within scope

### Requirement: Smart identity rechecks
Smart MUST recheck a newly generated ip or character positive set with minimum confidence below 0.75, or a newly generated none when its counterpart has a valid positive. Inconclusive research MUST preserve positive visual identification and mark it unverified.

#### Scenario: No unnecessary search
- **WHEN** both identity types are none or both are positive with minimum confidences of at least 0.75 and source options are off
- **THEN** the operation finishes after visual write-back without a research request

#### Scenario: Combine uncertain and opted-in fields
- **WHEN** the visual result contains ip at 0.74 and character at 0.90, only source_url is opted in and that URL is missing
- **THEN** the photo can be filtered by its visual tags before research returns
- **AND** one follow-up requests exactly ip and source_url
- **AND** a valid none for ip leaves the visual IP visible as unverified

#### Scenario: Missing counterpart
- **WHEN** a new character is none and the image has a manual positive IP with all source options disabled
- **THEN** only character is researched and the manual IP is never submitted

### Requirement: Independent stage retry
Research failure MUST leave committed visual tags usable. A retry MUST repeat only the failed stage after rechecking the original scope, active operation and current writable targets.

#### Scenario: Research fails after a manual edit
- **WHEN** research fails after visual write-back and a user manually sets one target before retry
- **THEN** the visual tags remain available and retry excludes the manual type
- **AND** no visual request is repeated and no empty request is sent

### Requirement: Bounded concurrent API processing
The built-in scheduler MUST enforce an integer limit of 1 to 8, default 8. Research MUST respect the Research batch capacity requirement. Claiming MUST be exclusive and ready stages MUST progress without starvation. Encoding and HTTP MUST NOT hold the queue write lock. Inbox validation and atomic application MUST remain serialized. Replacement MUST wait for the previous host to stop and drain.

#### Scenario: Saturated research
- **WHEN** two research calls are blocked at global limit four and multiple visual jobs are ready
- **THEN** two visual requests can progress, no third research request starts and no run is claimed twice
- **AND** once no eligible visual work remains, research may use all four slots subject to backoff

### Requirement: Invalidate obsolete operations
Cancellation, supersession, deletion, changed file signatures or library invalidation MUST prevent obsolete submissions, retries and writes. A new same-image operation with work MUST supersede the prior operation. A derived stage MUST NOT supersede its own parent.

#### Scenario: Superseded response
- **WHEN** an earlier operation returns after a new operation on the same image took precedence
- **THEN** the earlier response changes no tags and creates no follow-up

#### Scenario: Resubmit across engines
- **WHEN** a newer API or DSH submission overlaps pending work from the other engine
- **THEN** it supersedes the older run and any associated operation and pending plan
- **AND** neither switching engines back nor retrying an earlier failure can overwrite the newer result

#### Scenario: File replaced before transmission
- **WHEN** a claimed image changes on disk before encoding or before the HTTP request starts
- **THEN** the worker checks the disk signature again and stops the stale stage without uploading the replacement

#### Scenario: Changed while in flight
- **WHEN** a user sets a manual value after the request was sent
- **THEN** write-back skips that type while applying other valid targets

### Requirement: Connection-specific backoff
HTTP 429 MUST halve the affected connection's effective limit rounded down to at least one, impose bounded Retry-After or fallback backoff and allow at most two retries per processing attempt. Five consecutive successes after cooldown MUST restore one slot up to the configured ceiling. HTTP 401/403 MUST pause further submissions and retries for that connection until resumed. Waiting MUST release global capacity. Other eligible work MUST continue.

#### Scenario: Throttle and recover
- **WHEN** a connection running at four receives 429 and later completes five consecutive successes after cooldown
- **THEN** its limit first drops to two and then rises to three
- **AND** an independent connection can progress while it waits

#### Scenario: Exhaust retries
- **WHEN** the same run receives 429 on all three attempts
- **THEN** it fails with a sanitized error and no fourth attempt is made automatically

### Requirement: Batch progress and timing
The UI MUST distinguish queued, running, visual available, research pending, paused, failed and completed work. Counts MUST distinguish images from stage requests and retries. It MUST report throughput, success rate, estimated remaining time when measurable and stage durations for queueing, encoding, HTTP, backoff and validation/write-back. Diagnostics MUST omit secrets, paths, images, prompts and raw responses.

#### Scenario: Partial success and unknown ETA
- **WHEN** one image has completed both stages and another has saved visual tags but failed research
- **THEN** the batch shows one success, one research failure, two usable visual results and a 50% success rate
- **AND** a new batch with no throughput samples shows an unavailable estimate instead of zero remaining time

#### Scenario: Queue history and legacy processing
- **WHEN** a new batch runs after earlier failures
- **THEN** previous batches do not contribute to its counts or durations
- **AND** switching to DSH shows legacy queue counts even if no API operations exist
