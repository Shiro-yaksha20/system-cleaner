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
- Locate large or duplicate files that can be archived or deleted

### Monitoring
- See processor, graphics and memory use as it changes, and the space left on each drive
- Read temperatures, clock speeds and drive health where the hardware shares them

### Uninstaller and residual scan
- Review installed software with vendor and install-date metadata
- Remove applications and immediately scan for leftover files, folders, and registry keys
- Leftovers are matched by the app's exact name or install folder, and only removed once Windows no longer lists the app
- Inspect browser extensions to understand what auto-installs alongside software

### Productivity
- Quick Clean runs safe modules, creates a restore point, and removes clutter with one click
- Keyboard shortcuts (F5 refresh, Delete uninstall) streamline repetitive flows
- Activity log maintains a record of every cleanup action

### VirusTotal workspace
- Submit file hashes or uploads plus URLs to VirusTotal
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
Quick Clean is meant for routine maintenance. It focuses on low-risk modules, sets a restore point, and performs the scan and clean in one action.

### VirusTotal
Provide a VirusTotal API key under **Settings**. Then pick a file or paste a web address in the VirusTotal tab to check it.

---

## Project layout

```
SystemCleaner/
├── SystemCleaner.App/         # WPF client (Views, ViewModels, services, converters)
├── SystemCleaner.Core/        # Cleanup modules, startup manager, uninstall services
└── SystemCleaner.Tests/       # xUnit tests covering core logic
```

Supporting documentation lives under `docs/`, and publish artifacts default to `publish/`.

---

## Configuration and logs

- Settings: `%APPDATA%\SystemCleaner\settings.json`
- Diagnostic logs: `%LOCALAPPDATA%\SystemCleaner\logs\`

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
