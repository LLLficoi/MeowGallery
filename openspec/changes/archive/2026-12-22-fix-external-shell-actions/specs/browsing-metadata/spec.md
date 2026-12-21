## ADDED Requirements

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
