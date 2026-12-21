# Tasks — fix-release-medium-integrity

- [x] Recheck Explorer path: explorer is Medium, new MeowGallery from Explorer still Low
- [x] Inspect icacls: workspace/dist/exe carry inherited Low Mandatory Label
- [x] Relabel current dist app folder + zip to Medium
- [x] Verify ShellExecute-launched MeowGallery token integrity = 0x2000 (Medium)
- [x] Add automatic relabel step + warning to scripts/build-release.ps1
- [x] Update OpenSpec/docs, rebuild from a Medium shell, archive and push
