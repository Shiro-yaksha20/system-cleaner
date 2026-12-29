# Opens the built app, visits every tab and saves a picture of each. Fails if the app closes or logs an error.
param([string]$Exe, [string]$Out = 'screenshots')
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing, System.Windows.Forms

# The build machine starts at 1024x768, narrower than the window
if (Get-Command Set-DisplayResolution -ErrorAction SilentlyContinue) { Set-DisplayResolution 1920 1080 -Force }

New-Item -ItemType Directory -Force $Out | Out-Null
$logs = Join-Path $env:LOCALAPPDATA 'SystemCleaner\logs'
$app = Start-Process $Exe -PassThru
$automation = [System.Windows.Automation.AutomationElement]
$children = [System.Windows.Automation.TreeScope]::Children
$descendants = [System.Windows.Automation.TreeScope]::Descendants

function By($property, $value) { New-Object System.Windows.Automation.PropertyCondition($property, $value) }

try {
    $window = $null
    foreach ($try in 1..60) {
        Start-Sleep -Milliseconds 500
        if ($app.HasExited) { throw "The app closed while starting, code $($app.ExitCode)." }
        $window = $automation::RootElement.FindFirst($children, (By $automation::ProcessIdProperty $app.Id))
        if ($window) { break }
    }
    if (-not $window) { throw 'No window appeared.' }
    Start-Sleep -Seconds 5

    foreach ($tab in 'Overview', 'System Info', 'Cleaning', 'Startup', 'Uninstaller', 'VirusTotal', 'Settings') {
        $button = $window.FindFirst($descendants, (By $automation::NameProperty $tab))
        if (-not $button) { throw "No '$tab' tab." }
        $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        Start-Sleep -Seconds 4

        if ($app.HasExited) { throw "The app closed on '$tab', code $($app.ExitCode)." }
        $r = $window.Current.BoundingRectangle
        $picture = New-Object System.Drawing.Bitmap ([int]$r.Width), ([int]$r.Height)
        $graphics = [System.Drawing.Graphics]::FromImage($picture)
        $graphics.CopyFromScreen([int]$r.X, [int]$r.Y, 0, 0, $picture.Size)
        $picture.Save((Join-Path (Resolve-Path $Out) "$($tab.Replace(' ', '-').ToLower()).png"))
        Write-Host "$tab $($r.Width)x$($r.Height)"
    }
}
finally {
    if (-not $app.HasExited) { Stop-Process -Id $app.Id }
    if (Test-Path $logs) { Get-ChildItem $logs -File | ForEach-Object { Write-Host "--- $($_.Name)"; Get-Content $_.FullName | Write-Host } }
}

if ((Test-Path $logs) -and (Get-ChildItem $logs -File | Select-String -Pattern 'Exception' -List)) { throw 'The app logged an error, see above.' }
