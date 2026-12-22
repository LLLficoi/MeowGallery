# Photo Albums Delta

## ADDED Requirements

### Requirement: Ordered photo references
An album MUST have a stable album ID, name, ordered array of at least two distinct indexed ImageIds, a cover ImageId from that array and the cover source. It MUST NOT own photo objects, paths, pixels or copies of photo metadata. The same image MAY occur in multiple albums. Album operations MUST leave source albums, original files, gallery membership, per-photo tags and previews unchanged.

#### Scenario: Create from selected photos without AI
- **WHEN** the user selects photos B and A from different sources, displayed in that order, and creates an album without a model connection
- **THEN** the album references [B, A] and shows B as a fallback cover
- **AND** both images remain separately browsable and retain their source metadata and tags

#### Scenario: Invalid references
- **WHEN** a write would store a missing member, duplicate ID, fewer than two distinct IDs or a cover outside the album
- **THEN** no invalid album or partial change is saved

### Requirement: Edit and dissolve albums
The user MUST be able to rename, reorder, add selected photos, remove members and dissolve an album. Additions MUST append only new IDs. Creating or manually editing a membership to exactly duplicate another set MUST direct the user to the existing album regardless of order. Removing a member that would leave fewer than two MUST require confirmation to dissolve the album.

#### Scenario: Shared member and independent order
- **WHEN** an album [A, B] receives [B, C], is reordered to [C, A, B] and another album contains [B, D]
- **THEN** both album orders survive restart
- **AND** dissolving the first album leaves [B, D], all four photos, their caches and exclusion state intact

#### Scenario: Exact duplicate
- **WHEN** the user attempts to create [C, A, B] while [A, B, C] exists
- **THEN** the app offers to open the existing album without replacing its order or cover

### Requirement: Durable manual cover
The user MUST be able to choose any member as cover from its preview. A manual cover MUST survive reorder, restart, rescans, recognition and late AI responses while the member remains. Only an explicit new choice, successful user-requested return to AI or removal of that member may replace it. The UI MUST distinguish Manual, AI and Fallback.

#### Scenario: Manual selection during inference
- **WHEN** the user sets C as cover while an earlier AI cover request is pending and that request later selects B
- **THEN** C remains the manual cover on the card and in the preview after restart

#### Scenario: Restore AI
- **WHEN** the user explicitly requests AI selection for an album with a manual cover
- **THEN** a failed, cancelled or stale result leaves the manual choice intact
- **AND** a valid current result atomically changes the cover and its source to AI

### Requirement: Membership follows indexed identity
The system MUST preserve membership, order and cover across source relocation, offline periods and unchanged rescans. Removing indexed images MUST repair all affected albums atomically, preserve surviving order and dissolve albums left with fewer than two members. Losing the cover MUST select the first remaining member as Fallback in surviving albums. Explicit library removals MUST disclose affected albums before confirmation.

#### Scenario: Offline cover
- **WHEN** a manual cover becomes unreadable while still indexed
- **THEN** the app shows its cache, a marked temporary alternative or a placeholder without changing the saved choice
- **AND** relocating the source with the same ImageId restores the selected cover

#### Scenario: Library removal across two albums
- **WHEN** removing a source deletes only B from albums [A, B, C] and [B, D] with cover B
- **THEN** the first becomes [A, C] with fallback A and the second dissolves
- **AND** no original file is modified and D remains available in the gallery
