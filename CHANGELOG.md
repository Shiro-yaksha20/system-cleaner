# Changelog

All notable changes to this project will be documented in this file. The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## Unreleased

## 3.1.0 - 2026-12-31

### Changed: your own files can come back
- Large files, duplicates and leftover folders go to the Recycle Bin. Before, they were deleted for good.
- A leftover registry key is saved to a file before it is deleted. A double click on that file puts it back.
- Force uninstall no longer overwrites leftover files so that they cannot be recovered.
- The question before a cleanup says what goes to the Recycle Bin and what is deleted for good.

### Fixed: deleting the wrong things
- Temporary files less than a day old stay. Before, files that open programs and installers still used could go, and so could the folder that SystemCleaner itself was running from.
- A duplicate is compared with the kept copy again just before it goes. It stays if either file has changed.
- When a file was in Downloads and in a folder you filed it in, only copies within one folder were found. Now all folders are compared, and the filed copy is kept.
- Services that belong to Windows are never listed as leftovers.

### Fixed: things that did not work
- After a cleanup, parts of the page could stop updating.
- Restore points before a cleanup asked Windows for a kind that does not exist, and the uninstaller said one was made when Windows had refused.
- Memory use went blank on some computers.
- One folder that could not be read stopped the whole scan.
- VirusTotal: links open the report page, a known file can be refreshed, files up to 650 MB can be sent, and a used-up quota is reported at once.
- A damaged settings file lost the VirusTotal key.
- Extensions show for every Firefox profile, by name, and one damaged extension no longer hides the others.
- Ticks in the app list stay after a refresh.

### Added
- Brave extensions, and the script and graphics caches of Edge, Chrome and Brave.
- Web links and more script types from the Startup folder.

## 3.0.0 - 2026-12-29

### Changed: a new look
- The app uses the Windows 11 theme, with a normal title bar, a menu down the side and an icon of its own.
- Light and dark themes share one lavender accent. High contrast is left as you set it.
- The Clean button says how much it will free, and shows up once there is something to clean.
- The app list fills the Uninstaller page. Browser extensions and advice have their own tabs, and leftovers appear after you look for them.
- Pages stay usable while a scan runs.

### Security
- The sensor library no longer carries WinRing0, a driver Microsoft Defender blocks. Processor temperature now needs the free PawnIO driver.
- Icons are part of the app. Before, it fetched them from another website each time it opened.
- Moved from .NET 9, which no longer gets security fixes, to .NET 10.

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
- Size and date columns sorted by their letters, so 9 MB came above 10 GB.
- A clean folder showed "Not scanned yet" after a scan.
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
