# Changelog

All notable changes to this project will be documented in this file. The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## Unreleased
- Initial changelog scaffolding.

### Fixed: deleting the wrong things
- Leftovers found in the current user's registry were deleted from the machine-wide registry instead.
- Force uninstall removed an app's files even when its uninstaller failed or was cancelled.
- Leftovers were matched by part of a name, so uninstalling "Java" could remove "JavaScript" folders and keys.
- An install location of `C:\`, `Program Files` or a folder shared with another app could be deleted whole.
- Large and duplicate files were ticked for deletion straight after a scan.
- One file reached through a linked folder counted as its own duplicate.
- "Select all" in the uninstaller also ticked apps hidden by the search.
- An unticked leftover could still be removed if its row was still being edited.

### Fixed: things that did not work
- Uninstaller status, progress and leftover messages never updated on screen.
- New startup apps could not be disabled.
- Windows Temp, minidumps and the Firefox cache were never cleaned. Brave is now included.
- Freed space showed 0 B when a single file was in use.
- Uninstallers with an unquoted path, and MSI packages registered for repair, did not run.
- A saved theme and VirusTotal key could fail to load at startup.
- Two drives of the same model, or one failing sensor, could crash the monitor.
- VirusTotal quota never loaded.
- The current tab was not highlighted, the activity log squashed the file list, and some labels overlapped.
- Removing a Chrome or Edge extension reported success without removing it.

### Removed
- Driver leftovers: the scan was slow and the removal never succeeded.
