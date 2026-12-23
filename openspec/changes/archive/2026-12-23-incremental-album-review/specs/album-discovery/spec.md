## ADDED Requirements

### Requirement: Consolidated incremental review
Overlapping suggestions MUST form one review across pages and scans, including indirect overlap. Discovery SHALL compare unassigned images against compatible existing albums first. Existing members MUST serve only as references. Upload confirmation MUST disclose the additional reference scope. Manual album overlaps MUST remain intact. Per unassigned image, discovery may check up to three locally ranked albums, using up to two available reference images each, within the scan budget. The model MUST link at least one reference to the addition. Existing title, composition and provenance rules still apply. Target changes during requests MUST invalidate results.

#### Scenario: Connected groups
- **WHEN** suggestions contain AB, CD and BC
- **THEN** one review covers ABCD exactly once and confirmation or dismissal consumes all three suggestions

#### Scenario: A single new photo
- **WHEN** the user selects one unassigned photo and an existing set matches
- **THEN** review displays only the addition and names the target
- **AND** ignoring or pruning additions never changes the existing album
- **AND** only unmatched photos may form new sets
