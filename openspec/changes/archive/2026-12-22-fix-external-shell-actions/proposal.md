# Fix External Shell Actions in Low-Integrity Launches

## Problem

User reported all shell actions broken: original-link button no response, Show in folder raised `explorer.exe` application error `0xc0000142`, Open original reported Access Denied. Runtime process-token inspection showed the running MeowGallery process had **Low Integrity (S-1-16-4096)** (same as the DSH sandbox terminal); Windows blocks low-integrity processes from starting Explorer/browser/default viewers and ShellExecute returns access denied/0xc0000142. A normal full-access command runs at **Medium Integrity**, where shell launching is allowed.

## Change

- Centralize external actions in `ExternalActions`.
- Detect Low Integrity and return an actionable Chinese explanation instead of cryptic errors: relaunch MeowGallery from ordinary Windows Explorer, not a sandbox terminal.
- At Medium Integrity use explicit system paths (`%WINDIR%\explorer.exe`, `%SystemDrive%\Windows\System32\rundll32.exe`) with direct-process/alternative fallbacks for URLs, files and `/select` folder reveal, plus existing ShellExecute as primary/fallback.
- Apply to tag original links, Open original, Show in folder, OpenStreetMap link, data-folder button; show explicit message box for low-integrity clicks and a startup toast warning.

## Out of scope

- Cannot raise a Low Integrity process's token from inside itself (Windows security boundary); user must relaunch from normal Windows Explorer. No credential/UAC bypass.
- Unrelated image editing, metadata or AI changes are untouched.
