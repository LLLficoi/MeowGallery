# Library Management Specification

## Purpose

定义本地图库的来源、扫描、身份、原图只读边界与移除行为。

## Requirements

### Requirement: Source import and scoped scanning
The system MUST support adding folder sources (recursive supported-image scan) and single-file sources (index only the selected file, not siblings). The system SHOULD also accept folder/file drops and startup folder arguments.

#### Scenario: Add a folder source
- **WHEN** the user adds a folder containing supported images in subfolders
- **THEN** each supported image is indexed with a `SourceId`, stable `ImageId`, relative path and cached metadata
- **AND** unsupported files are ignored

#### Scenario: Add one image as a single-file source
- **WHEN** the user adds a single image file
- **THEN** the library contains only that image for the source
- **AND** other images in the same directory are not scanned

### Requirement: Incremental rescan and stable identity
The system MUST reuse `ImageId` for unchanged images across rescans and data-store migrations. A rescan MUST skip unchanged files (same fast signature) for metadata and thumbnail re-reading and ONLY process new or changed files. Images that are temporarily offline MUST remain indexed and appear offline rather than being removed.

#### Scenario: Unchanged rescan
- **WHEN** the user triggers F5 and no supported file changed
- **THEN** no new `ImageId` is reported and no metadata/thumbnail is decoded again

#### Scenario: Temporary offline source
- **WHEN** a source folder is unavailable during a rescan
- **THEN** its existing image records and tags remain in the library
- **AND** the source is marked offline and can be relocated later

### Requirement: Source relocation
The system SHALL support relocating an offline folder source to a new directory after the original path is moved, preserving existing image identities, tags and cached thumbnails where files match. It MUST validate that the target is not already owned by another source and MUST fall back to a rescan when source paths are unchanged.

#### Scenario: Relocate a moved folder
- **WHEN** the user relocates an offline source to the folder where its files were moved
- **THEN** existing `ImageId`s are retained for matched files
- **AND** tags and cached previews remain associated with the same images

### Requirement: Read-only original images and library removal
The system MUST NOT copy, rename, move, modify or write EXIF/original bytes of source images. Removing a source or deleting an image from the library MUST only remove index rows and cache references; it MUST NOT delete source files. A removed folder image MUST be recorded in the exclusion table so an F5 rescan does not re-add it; removing a single-file source removes its only image as well.

#### Scenario: Delete an image from the library
- **WHEN** the user chooses “delete from library” for a folder image
- **THEN** its index record, tag assignments and thumbnail references are removed
- **AND** the original file is still present with unchanged content and modification time
- **AND** a later rescan does not re-add it because the exclusion is persisted

#### Scenario: Remove a source
- **WHEN** the user removes a source from the library
- **THEN** the source and its images are removed from the library
- **AND** original files are untouched

### Requirement: Supported image formats
The system SHALL accept at least JPG/JPEG/JPE/JFIF, PNG, BMP, GIF, TIF/TIFF, WEBP, HEIC/HEIF, AVIF and JXR/WDP extensions. Decoding MUST use installed Windows WIC codecs; a missing codec MUST produce a preview error for that image without crashing the library.

#### Scenario: Missing WIC codec
- **WHEN** an indexed image format has no installed decoder
- **THEN** the image remains in the library
- **AND** the preview reports a load error instead of terminating the application
