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

### Requirement: Safe external shell actions
The application MUST detect when it is running at Low Integrity before opening links, original files or Explorer. In that state it MUST NOT present opaque ShellExecute errors; it MUST explain that Windows blocks external-app launches from a low-integrity/sandbox process and instruct the user to relaunch MeowGallery from ordinary Windows Explorer. At normal Medium Integrity it SHALL open http/https links, originals and `/select` file locations using ShellExecute and/or absolute system executable paths with fallback strategies; failure notifications MUST include a readable reason.

#### Scenario: Low integrity click
- **WHEN** the process token is Low Integrity and the user clicks Open original, Show in folder or Open original link
- **THEN** the app shows the restricted-launch explanation instead of calling ShellExecute
- **AND** the original file and browser/Explorer state are untouched

#### Scenario: Normal medium integrity click
- **WHEN** MeowGallery runs at Medium Integrity
- **THEN** links open in the default browser, original photos in the default viewer, and Show in folder opens Explorer with the file selected
- **AND** URL/file normalization is unchanged and no personal path or token is written to logs

### Requirement: Release output launches at normal integrity from Explorer
Published MeowGallery files MUST NOT inherit a Low Mandatory Label from a sandbox-managed workspace. The release packager MUST explicitly assign Medium integrity to the published app folder (inheritable for its files) and zip. When packaging runs in a shell that cannot raise the integrity label, it MUST warn loudly with remediation. A normally launched release from Windows Explorer MUST run at Medium Integrity so external shell actions (browser, original viewer, Explorer reveal) are not blocked.

#### Scenario: Explorer launch of packaged app
- **WHEN** the user double-clicks the packaged MeowGallery.exe in ordinary Windows Explorer
- **THEN** the new process token is Medium Integrity (`S-1-16-8192` / RID `0x2000`)
- **AND** Open original link, Show in folder and Open original successfully call the normal shell launchers

#### Scenario: Packaging from sandbox workspace
- **WHEN** the workspace folder inherited Low Mandatory Label
- **THEN** build-release relabels the app folder and zip to Medium from a Medium build shell
- **AND** failure to relabel produces a visible warning instead of a silently low-integrity release
