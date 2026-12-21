# Browsing & Metadata Specification

## Purpose

定义桌面浏览、排序、预览、元数据展示、筛选与批量选择。

## Requirements

### Requirement: Three-pane gallery workspace
The main window MUST provide a left pane for library sources and tag filters, a center pane for the image collection, and a right pane for preview and photo details. The collection MUST support a virtualized grid view and a detailed list view.

#### Scenario: Browse a large folder
- **WHEN** the user opens a folder with hundreds of images
- **THEN** the center pane shows a virtualized thumbnail grid or a list with thumbnails
- **AND** selecting a photo shows a larger preview and its details on the right

### Requirement: Sorting and view persistence
The system SHALL sort by natural name order or file modification time, ascending or descending, and remember the chosen sort field, direction and view mode across restarts.

#### Scenario: Natural name sort
- **WHEN** images are named `IMG_2.jpg` and `IMG_10.jpg` and sorted by name ascending
- **THEN** `IMG_2` appears before `IMG_10`

#### Scenario: Persist sorting choice
- **WHEN** the user switches to modification-date descending and list view
- **THEN** those choices are restored on next launch

### Requirement: Preview and lightbox navigation
The right pane SHALL show a fit-to-area preview with orientation corrected in memory. Clicking/double-clicking MUST open a large preview supporting previous/next navigation, wrapping and keyboard navigation (including Escape to close). The preview MUST NOT modify the original file.

#### Scenario: Move through large previews
- **WHEN** the lightbox is open on a photo
- **THEN** left/right arrows or navigation controls move to adjacent photos and wrap at the ends
- **AND** Escape closes the lightbox and returns to the gallery

### Requirement: Photo metadata display
The detail pane SHALL display available shooting time, GPS coordinates and altitude, camera make/model, ISO, lens, source album, directory and file modification time. It MUST show “未记录/unknown” when fields are absent. Opening OpenStreetMap MUST require an explicit user click and only then use the external link.

#### Scenario: Photo with EXIF
- **WHEN** a JPEG contains shooting time, camera model, ISO and GPS
- **THEN** the right pane displays the decoded values
- **AND** a clickable OpenStreetMap link is shown only when coordinates exist

### Requirement: Source and tag filtering
The left pane MUST filter by source, by tag types and by both together. Multiple tag types combine with AND. Within a multi-select tag type the selected values combine with OR. A type with no filter selected means all; clearing filters restores all images.

#### Scenario: Filter by source and tag
- **WHEN** the user selects a source and a tag value
- **THEN** only images from that source that match the tag remain visible
- **AND** clearing all filters restores the full collection

### Requirement: Batch selection and batch actions
The toolbar MUST expose a batch mode with per-image selection, select-all under the current filter, clear, exit and a context action bar. The wired batch actions MUST include “update AI tags” and “delete from library”. Delete from library is subject to the read-only original guarantees.

#### Scenario: Batch update selected photos
- **WHEN** the user enters batch mode and selects several photos
- **THEN** the bottom action bar offers AI tag update and library removal for the selected set
- **AND** exiting batch mode clears the selection state
