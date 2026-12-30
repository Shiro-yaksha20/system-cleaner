# SystemCleaner

SystemCleaner is a Windows desktop utility built with .NET 10 and WPF. It combines disk cleanup, system monitoring, and a modern uninstaller so users can review everything in one place before removing it.

![The uninstaller, with the installed apps and what they left behind](docs/images/uninstaller.png)

![The overview, with counts of apps, startup items and cleanup items](docs/images/overview.png)

---

## Capabilities

### Cleanup and storage
- Remove Windows, user, and application temporary data
- Clear browser caches for Edge, Chrome, Firefox, and Brave
- Clean diagnostic logs, crash dumps, and other telemetry artifacts
- Find large files, and files stored more than once, and move the ones you tick to the Recycle Bin
- Keep temporary files less than a day old, because an open program may still need them

### Monitoring
- See processor, graphics and memory use as it changes, and the space left on each drive
- Read temperatures, clock speeds and drive health where the hardware shares them

### Uninstaller and residual scan
- Review installed software with vendor and install-date metadata
- Remove applications and immediately scan for leftover files, folders, and registry keys
- Leftovers are matched by the app's exact name or install folder, and only removed once Windows no longer lists the app
- Leftover folders go to the Recycle Bin, and registry keys are saved to a file before they are deleted
- Inspect browser extensions to understand what auto-installs alongside software

### Productivity
- Quick Clean asks Windows for a restore point, then clears temporary files, browser caches and diagnostic data
- Keyboard shortcuts (F5 refresh, Delete uninstall) streamline repetitive flows
- Activity log maintains a record of every cleanup action

### VirusTotal workspace
- Check files up to 650 MB and web addresses. A file VirusTotal already knows is not uploaded
- Keep the session's scans with engine verdicts, and see how much of the daily quota remains

---

## Build and run

Install prerequisites:
- Windows 10 version 1903 or later (Windows 11 recommended)
- .NET 10 SDK (includes the runtime)

Clone and run:

```powershell
git clone https://github.com/Shiro-yaksha20/system-cleaner.git
cd system-cleaner

dotnet build SystemCleaner.sln
dotnet run --project SystemCleaner.App/SystemCleaner.App.csproj
```

Execute the automated tests:

```powershell
dotnet test SystemCleaner.sln
```

Publish a release build that you can distribute for manual install:

```powershell
dotnet publish SystemCleaner.App/SystemCleaner.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish/win-x64
```

---

## Working with the app

1. Start SystemCleaner with elevated permissions so hardware sensors and uninstall operations can run without prompts.
2. Press **Scan** to populate each module (cleanup, residuals, browser extensions, etc.).
3. Review detections in the grid and tick what you want to remove. Large and duplicate files start unticked.
4. Press **Clean** to remove what is ticked. The button says how much space that frees, and the activity log lists each step.

### Quick Clean
Quick Clean is meant for routine maintenance. It scans and clears temporary files, browser caches and diagnostic data in one action, and never touches your own files. These are deleted for good. Windows makes at most one restore point a day, and only when system protection is on. A restore point covers Windows and its settings, not your documents.

### VirusTotal
Provide a VirusTotal API key under **Settings**. Then pick a file or paste a web address in the VirusTotal tab to check it.

---

## Project layout

```
SystemCleaner/
├── SystemCleaner.App/         # WPF client (Views, ViewModels, services, converters)
├── SystemCleaner.Core/        # Cleanup modules, startup manager, uninstall services
└── SystemCleaner.Tests/       # xUnit tests: cleanup, leftovers, extensions, VirusTotal, settings
```

Releases are described in [docs/RELEASE_PROCESS.md](docs/RELEASE_PROCESS.md). `docs/archive/` holds plans and notes from version 2, which no longer match the app.

---

## Configuration and logs

- Settings: `%APPDATA%\SystemCleaner\settings.json`
- Diagnostic logs: `%LOCALAPPDATA%\SystemCleaner\logs\`
- Registry keys removed as leftovers: `%LOCALAPPDATA%\SystemCleaner\registry-backups\`. Double-click a file to put its key back.

---

## Known limitations

**Processor temperature** – Reading it needs the free [PawnIO](https://pawnio.eu/) driver and SystemCleaner running as administrator. Older versions carried the WinRing0 driver instead, which Microsoft Defender blocks because it can be abused.

**AMD Ryzen Mobile CPU telemetry** – Some ASUS ROG laptops expose temperature and clock sensors only through proprietary Armoury Crate interfaces. LibreHardwareMonitor cannot read those buses, so SystemCleaner reports "N/A" for the affected metrics even though CPU load remains available.

---

## Credits

- [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) for sensor access
- [VirusTotal](https://www.virustotal.com/) for file and URL scanning


---

## Licence

SystemCleaner is under the [MIT licence](LICENSE). The libraries it uses keep their own licences.
