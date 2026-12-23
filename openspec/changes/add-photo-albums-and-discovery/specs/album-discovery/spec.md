# Album Discovery Delta

## ADDED Requirements

### Requirement: Explicit and isolated discovery scope
Discovery MUST run only on user request, independently of tag runs. All-library mode MUST snapshot every indexed ImageId regardless of filters or membership. Selection mode MUST snapshot the distinct checked IDs, including hidden ones. Only unassigned in-scope photos may be suggested. Extra album references require explicit upload confirmation. Neither mode may change tags, trigger tagging or consume tag jobs.

#### Scenario: All photos with an active filter
- **WHEN** 20 of 500 indexed photos are visible and the user chooses all-library discovery
- **THEN** the scope states 500, including photos already in albums
- **AND** unreadable images are reported as skipped and later imports are excluded

#### Scenario: Change selection after starting
- **WHEN** the user starts discovery on A, B and C with C hidden, then checks D next to B on disk
- **THEN** only A, B and C are eligible as new members and D cannot enter the scan through file proximity
- **AND** a single readable new photo can be compared with authorized existing album references

#### Scenario: Ordinary gallery activity
- **WHEN** the user imports photos, runs F5 or updates AI tags
- **THEN** no discovery or cover request starts and no existing album is regrouped

### Requirement: Multi-signal set recognition
The harness MUST apply content-specific album membership rules and consider visual continuity, capture context, local save sequences and active tags. It MUST distinguish capture time from creation and modification times. Portrait and cosplay suggestions MUST have corroborated evidence of the same shoot. Similar clothing, filename sequence or nearby timestamp alone MUST NOT establish membership. An empty result MUST be accepted.

#### Scenario: Faceless detail in a sequence
- **WHEN** an untagged portrait, back view and cropped prop detail share distinctive set details and sequential save names but lack EXIF
- **THEN** the harness can compare all three and propose them together with visible reasons without naming a person

#### Scenario: Mixed downloads
- **WHEN** a consecutive download contains two unrelated shoots featuring the same Coser in similar clothing and one unrelated screenshot
- **THEN** the harness allows separate groups and leaves unsupported photos ungrouped
- **AND** it does not merge the shoots solely on clothing, identity or file order

#### Scenario: Cross-source candidates
- **WHEN** photos have unrelated file names and save dates across two sources but matching distinctive visual features
- **THEN** visual retrieval can nominate them for comparison independently of sequence or directory

### Requirement: Bounded comparison and validated AI covers
Discovery MUST use bounded comparison pages and a finite request budget. Cross-page comparisons MUST enforce the content rules for the entire group. Overlapping valid suggestions MUST follow consolidated incremental review. The model MUST choose a representative, clear member for each new group independent of file order or face visibility. Standalone AI cover selection MUST consider all members and MUST NOT change membership.

#### Scenario: Cross-page bridge
- **WHEN** AB and BC are valid compatible suggestions on different pages
- **THEN** the review presents ABC once
- **AND** shared membership cannot bypass the common official release requirement for CG

#### Scenario: Long set
- **WHEN** the model verifies one coherent set across several pages
- **THEN** it chooses a final cover among the page winners without dropping members from earlier pages

### Requirement: Strict discovery response validation
A response MUST match its version, request and scope. Each group MUST have at least two distinct in-page members, valid evidence, finite confidence in [0,1] and a cover from that group. Groups on a page MUST be disjoint. A standalone cover response MUST choose exactly one eligible slot.

#### Scenario: Invalid model response
- **WHEN** a page returns an unknown slot, duplicate member, mismatched request, out-of-group cover or invalid confidence
- **THEN** the whole affected page is rejected with no partial candidate and other independent pages can continue

#### Scenario: Representative image is later in the order
- **WHEN** the model chooses the third member over a blurred first frame
- **THEN** the candidate uses the third member as its AI cover without reordering the photos

### Requirement: Review before creation
The system MUST separate pending suggestions from albums. New-set review MUST show members, reasons and cover and allow removal, reordering and cover changes. Addition review MUST name the target and show only additions. Confirmation MUST recheck store, membership, signatures, target revision and duplicates, then atomically consume contributing suggestions and create or append. Repeated scans MUST NOT overwrite albums or duplicate identical sets.

#### Scenario: Correct a suggestion
- **WHEN** a user removes an unrelated image, manually chooses a cover and confirms the remaining three
- **THEN** only the three reviewed members appear in the new album with the manual cover
- **AND** reopening the review or repeating confirmation does not create another copy

#### Scenario: Repeat recognition after manual edits
- **WHEN** a new scan suggests the same IDs as an existing album in a different order with a different cover
- **THEN** no duplicate suggestion appears and the existing name, order and manual cover remain intact
- **AND** verified additions require separate confirmation before appending and dismissal leaves the album untouched

#### Scenario: Stale or dismissed candidate
- **WHEN** a member is deleted or replaced before confirmation, or the suggestion is ignored
- **THEN** no album is created from that suggestion and no image is deleted by review
- **AND** other valid pending suggestions remain reviewable after restart

### Requirement: Informed uploads and connection isolation
Before uploading for discovery or cover selection the app MUST show scope, destination, model, image format, request count limit, retry allowance and possible charges and require confirmation. Every attempt MUST recheck scope, signatures, active destination, credentials and cancellation. It MUST NOT silently change processors.

#### Scenario: Send a comparison page
- **WHEN** the user confirms upload
- **THEN** only an orientation-corrected metadata-free JPEG sheet up to 1600 pixels on the longest edge, relative cues, temporary slots, request identifiers and instructions are sent per page
- **AND** no original files, paths, file names, exact timestamps, GPS or tag values are sent and no search tools are enabled

#### Scenario: Decline or change destination
- **WHEN** a user declines upload or changes the bound connection after confirming
- **THEN** no further requests for this scan are sent to either destination
- **AND** manual creation, editing and selection of a cover remain available

#### Scenario: Authentication or throttling
- **WHEN** credentials are missing or an attempt returns 401 or 403
- **THEN** delivery stops with an actionable message without logging secrets or image data
- **AND** a 429 response on an authorized connection allows at most two retries per request within the displayed limit

### Requirement: Progress, cancellation and stale work
The UI MUST report progress, skipped files, failures and candidate counts and allow cancellation. Work MUST stop on cancellation or store change. Late results MUST be discarded. Committed pending suggestions MUST survive restart without automatic upload resumption.

#### Scenario: Stop a large scan
- **WHEN** the user cancels after two suggestions have been committed while another page is in flight
- **THEN** no new request starts and the late page creates no suggestion
- **AND** the two committed suggestions remain available in the original store after restart
