# Opens the built app, visits every tab, runs a scan and saves a picture of each. Fails if the app closes or logs an error.
# -Dark starts in the dark theme at the smallest window size.
# -Clean also removes what the scan ticks. That is real: use it only on a throwaway machine.
param([string]$Exe, [string]$Out = 'screenshots', [switch]$Dark, [switch]$Clean)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing, System.Windows.Forms

# The build machine starts at 1024x768, narrower than the window
if (Get-Command Set-DisplayResolution -ErrorAction SilentlyContinue) { Set-DisplayResolution 1920 1080 -Force }

New-Item -ItemType Directory -Force $Out | Out-Null
$logs = Join-Path $env:LOCALAPPDATA 'SystemCleaner\logs'
$settings = Join-Path $env:APPDATA 'SystemCleaner'
New-Item -ItemType Directory -Force $settings | Out-Null
Set-Content (Join-Path $settings 'settings.json') "{ `"Theme`": $([int]$Dark.IsPresent), `"RequireConfirmation`": $((-not $Clean).ToString().ToLower()) }"
$app = Start-Process $Exe -PassThru
$automation = [System.Windows.Automation.AutomationElement]
$children = [System.Windows.Automation.TreeScope]::Children
$descendants = [System.Windows.Automation.TreeScope]::Descendants

function By($property, $value) { New-Object System.Windows.Automation.PropertyCondition($property, $value) }

function Find($type, $name) {
    $window.FindFirst($descendants, (New-Object System.Windows.Automation.AndCondition(
        (By $automation::ControlTypeProperty ([System.Windows.Automation.ControlType]::$type)), (By $automation::NameProperty $name))))
}

function Save($name) {
    if ($app.HasExited) { throw "The app closed on '$name', code $($app.ExitCode)." }
    $r = $window.Current.BoundingRectangle
    $picture = New-Object System.Drawing.Bitmap ([int]$r.Width), ([int]$r.Height)
    $graphics = [System.Drawing.Graphics]::FromImage($picture)
    $graphics.CopyFromScreen([int]$r.X, [int]$r.Y, 0, 0, $picture.Size)
    $picture.Save((Join-Path (Resolve-Path $Out) "$($name.Replace(' ', '-').ToLower())$(if ($Dark) { '-dark' }).png"))
    Write-Host "$name $($r.Width)x$($r.Height)"
}

function Press($name) {
    $button = Find Button $name
    if (-not $button) { throw "No '$name' button." }
    $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

try {
    # The packaged app can show its window well before its contents, so wait for the menu and not only the window
    $clock = [System.Diagnostics.Stopwatch]::StartNew()
    $ready = $null
    while (-not $ready -and $clock.Elapsed.TotalSeconds -lt 45) {
        Start-Sleep -Milliseconds 500
        if ($app.HasExited) { throw "The app closed while starting, code $($app.ExitCode)." }
        $window = $automation::RootElement.FindFirst($children, (By $automation::ProcessIdProperty $app.Id))
        if ($window) { $ready = Find TabItem 'Overview' }
    }
    if (-not $ready) { throw "The menu did not appear in 45 seconds. Window found: $([bool]$window)." }
    Write-Host "Menu ready after $([int]$clock.Elapsed.TotalSeconds) s"
    [System.Windows.Forms.Cursor]::Position = New-Object System.Drawing.Point 0, 0 # no tooltips in the pictures
    Start-Sleep -Seconds 5
    if ($Dark) { $window.GetCurrentPattern([System.Windows.Automation.TransformPattern]::Pattern).Resize(900, 580) }

    foreach ($tab in 'Overview', 'System Info', 'Cleaning', 'Startup', 'Uninstaller', 'VirusTotal', 'Settings') {
        $item = Find TabItem $tab
        if (-not $item) { throw "No '$tab' tab." }
        $item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Start-Sleep -Seconds 2
        Save $tab

        if ($tab -eq 'Cleaning') {
            Press 'Scan'
            foreach ($try in 1..120) { Start-Sleep -Seconds 1; if (Find Button 'Scan again') { break } }
            if (-not (Find Button 'Scan again')) { throw 'The scan did not finish.' }
            Start-Sleep -Seconds 1
            Save 'Cleaning scanned'

            if ($Clean) {
                $buttons = $window.FindAll($descendants, (By $automation::ControlTypeProperty ([System.Windows.Automation.ControlType]::Button)))
                $name = $buttons | ForEach-Object { $_.Current.Name } | Where-Object { $_ -like 'Clean *' } | Select-Object -First 1
                Press $name
                $result = $null
                foreach ($try in 1..120) {
                    Start-Sleep -Seconds 1
                    if (Test-Path $logs) { $result = Get-ChildItem $logs -File | Select-String -Pattern 'Cleanup: (Freed .+)' | Select-Object -Last 1 }
                    if ($result) { break }
                }
                Start-Sleep -Seconds 3
                Save 'Cleaning cleaned'
                $result = if ($result) { $result.Matches[0].Groups[1].Value }
                if (-not $result -or $result -match '^Freed 0 ') { throw "Cleaning did not finish or freed nothing: '$result'." }
                if (-not (Find Button 'Scan again')) { throw 'The page did not come back after cleaning.' }
                Write-Host "Pressed '$name'. $result"
            }
        }
        if ($tab -eq 'Uninstaller') {
            $row = $window.FindFirst($descendants, (By $automation::ControlTypeProperty ([System.Windows.Automation.ControlType]::DataItem)))
            $tick = $row.FindFirst($descendants, (By $automation::ControlTypeProperty ([System.Windows.Automation.ControlType]::CheckBox)))
            $tick.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
            Start-Sleep -Seconds 1
            Press 'Find leftovers'
            Start-Sleep -Seconds 8
            Save 'Uninstaller leftovers'
        }
    }
}
finally {
    if (-not $app.HasExited) { Stop-Process -Id $app.Id }
    if (Test-Path $logs) { Get-ChildItem $logs -File | ForEach-Object { Write-Host "--- $($_.Name)"; Get-Content $_.FullName | Write-Host } }
}

if ((Test-Path $logs) -and (Get-ChildItem $logs -File | Select-String -Pattern 'Exception' -List)) { throw 'The app logged an error, see above.' }
