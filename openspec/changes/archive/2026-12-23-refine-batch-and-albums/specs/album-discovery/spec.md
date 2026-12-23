## ADDED Requirements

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
