# Album Discovery Specification

## Purpose

定义套图比较的内容范围、跨页校验与证据要求。

## Requirements

### Requirement: Content-specific album membership
Discovery MUST restrict candidates and cross-page unions to one supported kind. Active content labels constrain the model. Unlabelled images require explicit visual identification. The app MUST keep work names and URLs local, exclude unrelated kinds, pack compatible comparisons into bounded pages and skip repeated fragments of previously verified long candidates. After verification the system SHOULD select the merged cover from the two page winners when both are still members.

#### Scenario: Portraits and illustration variants
- **WHEN** real portrait or cosplay shots share distinctive shoot details
- **THEN** they remain eligible including supporting detail shots
- **AND** illustrations require matching subject geometry across all members, allowing local edits or restyling but rejecting shared character or palette alone

#### Scenario: Game and comic identity
- **WHEN** scenes change within a game or pages change within a comic
- **THEN** screenshots may group by the same game and comic pages by the same work, with explicit model evidence and no conflicting local identities

#### Scenario: Official CG only
- **WHEN** CG images lack a verified common official set URL
- **THEN** the system MUST reject them even with shared game, platform or ordinary post tags
- **AND** discovery never performs a search or changes the tag queue
- **AND** only active manual links or verified research release links with confidence at least 0.90 qualify, with a common URL across the entire group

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
