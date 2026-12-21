# Clear Inherited Low Mandatory Label from Release Output

## Problem

Even after the app was relaunched by opening `dist\MeowGallery\MeowGallery.exe` in Windows Explorer, the new process was still Low Integrity (`S-1-16-4096`). `icacls` showed why: the DSH-managed workspace root and its `dist` subtree carry `Mandatory Label\Low Mandatory Level:(OI)(CI)(NW)`. Published EXEs inherit that Low label, so Explorer-launched processes run at Low Integrity too and Windows still blocks ShellExecute (Explorer/browser/default image viewer).

The earlier code-side guard was useful but the relaunch advice was insufficient until the published file label is Medium. The Explorer process itself is Medium (`0x2000`).

## Change

- After publishing and zipping, `scripts/build-release.ps1` explicitly sets `Mandatory Label\Medium` on `dist\MeowGallery` recursively `(OI)(CI)` and on the zip.
- If relabeling fails (for example a Low-integrity build shell cannot raise labels), emit a prominent warning telling the packager to run from a normal Medium shell.
- Current `dist\MeowGallery` and zip were relabeled Medium and verified: launching via ShellExecute (Explorer-equivalent) yields a MeowGallery process with token integrity `0x2000`.
- The existing Low-integrity guard message remains as a last-resort diagnostic.

## Out of scope

- No change to library data, tag behavior, AI worker or credentials.
- No UAC/token bypass from inside the app.
