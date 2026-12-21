## ADDED Requirements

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
