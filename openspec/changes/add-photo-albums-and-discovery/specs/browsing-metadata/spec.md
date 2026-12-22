# Browsing and Metadata Delta

## ADDED Requirements

### Requirement: Independent content and layout controls
The main toolbar MUST offer “图库 / 相册集” next to “缩略图 / 列表”. Content and layout MUST be independent. Startup MUST show the gallery using the saved layout and sort. The gallery MUST retain every matching photo regardless of album membership. Changing content MUST clear batch selection and preserve the gallery's filters, sort and still-available selection and scroll anchor.

#### Scenario: Switch while browsing filtered photos
- **WHEN** a user in a filtered gallery list with batch selections chooses 相册集
- **THEN** albums appear in list layout and no photo batch action remains active
- **AND** switching to thumbnails and returning to 图库 shows the original filtered photos in thumbnail layout at the retained location

#### Scenario: First visit
- **WHEN** the user opens 相册集 with no albums
- **THEN** the empty state offers guidance for manual creation and discovery without initiating any upload

### Requirement: Album browsing and scoped preview
Album cards and rows MUST display a cover, name and total member count. Selecting one MUST preview the cover and album information. Filtering MUST require at least one individual member to pass the entire existing gallery predicate and distinguish matched from total counts. Opening an album MUST show its full ordered membership. Album-level commands MUST NOT act as library removal of the cover.

#### Scenario: Filter across members
- **WHEN** one member matches only the source filter and another matches only the tag filter
- **THEN** the album is hidden unless a single member satisfies both
- **AND** if one of twelve satisfies both, the album shows one match out of twelve and offers to view all twelve

#### Scenario: Navigate a set
- **WHEN** the user opens an album by double-click or Enter and opens a member in the lightbox
- **THEN** previous and next wrap within the saved album order and Escape returns to the same member
- **AND** returning to the album list restores the previous filtered context
- **AND** opening that photo from 图库 still navigates the normal gallery sequence

### Requirement: Album commands in gallery batch mode
Batch mode MUST keep the existing AI tagging and library removal actions and offer manual creation, addition to an album and recognition of selected photos. Creation and recognition MUST require at least two distinct selections.

#### Scenario: Select one photo
- **WHEN** exactly one photo is checked
- **THEN** it can be added to an existing album while creation and recognition of the selection are unavailable
- **AND** updating its tags and removing it from the library remain available
