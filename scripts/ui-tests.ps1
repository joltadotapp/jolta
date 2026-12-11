# Runs automated end-to-end UI journeys against the built Windows Jolta app
# using cua-driver (UIA element_token + background delivery) and an isolated
# temp data directory seeded with jolta.exe. Never touches %LOCALAPPDATA%\Jolta
# or any pre-existing Jolta.exe process.
#
#   scripts/ui-tests.ps1                                   all journeys (Release | ARM64)
#   scripts/ui-tests.ps1 -Filter launch-and-open           single journey
#   scripts/ui-tests.ps1 -SkipLeakCheck                    skip leak-check
#   scripts/ui-tests.ps1 -Configuration Debug              run against Debug build
[CmdletBinding()]
param(
    [string]$Configuration = "Release",
    [string]$Platform = "ARM64",
    [string[]]$Filter = @(),
    [switch]$SkipLeakCheck
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$Root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path

# Resolve Jolta.exe for the requested Configuration + Platform.
$Rid = switch ($Platform.ToUpperInvariant()) {
    "ARM64" { "win-arm64" }
    "X64"   { "win-x64" }
    "X86"   { "win-x86" }
    default { "win-$($Platform.ToLowerInvariant())" }
}
$App = Join-Path $Root "windows\Jolta\bin\$Platform\$Configuration\net10.0-windows10.0.22621.0\$Rid\Jolta.exe"
if (-not (Test-Path $App)) {
    $binBase = Join-Path $Root "windows\Jolta\bin\$Platform\$Configuration"
    if (Test-Path $binBase) {
        $foundApp = Get-ChildItem -Path $binBase -Filter "Jolta.exe" -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($foundApp) { $App = $foundApp.FullName }
    }
}

# Resolve jolta.exe CLI helper (prefer windows\Helpers\jolta.exe, fallback target\...\jolta.exe).
$CargoProfile = if ($Configuration -ieq "Debug") { "debug" } else { "release" }
$TargetTriple = switch ($Platform.ToUpperInvariant()) {
    "ARM64" { "aarch64-pc-windows-msvc" }
    "X64"   { "x86_64-pc-windows-msvc" }
    default { "aarch64-pc-windows-msvc" }
}
$JoltaCandidates = @(
    (Join-Path $Root "windows\Helpers\$($Platform.ToLowerInvariant())\jolta.exe"),
    (Join-Path $Root "windows\Helpers\jolta.exe"),
    (Join-Path $Root "target\$TargetTriple\$CargoProfile\jolta.exe"),
    (Join-Path $Root "target\$CargoProfile\jolta.exe"),
    (Join-Path $Root "target\$TargetTriple\release\jolta.exe"),
    (Join-Path $Root "target\release\jolta.exe"),
    (Join-Path $Root "target\$TargetTriple\debug\jolta.exe"),
    (Join-Path $Root "target\debug\jolta.exe")
)
$Jolta = $JoltaCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1

$CuaDriverCmd = Get-Command "cua-driver" -ErrorAction SilentlyContinue
if (-not $CuaDriverCmd) {
    throw "cua-driver not found on PATH. Install cua-driver before running Windows UI tests."
}
$script:CuaDriverPath = $CuaDriverCmd.Source

if (-not (Test-Path $App)) {
    throw "Build the Windows app first ($Configuration | $Platform): missing $App"
}
if (-not $Jolta) {
    throw "Build jolta.exe first (scripts/build-core.ps1): checked $($JoltaCandidates -join ', ')"
}

# Available journeys in execution order.
$AllJourneys = @(
    "leak-check",
    "launch-and-open",
    "compose-set-aside-and-resume",
    "calendar-month-view",
    "settings-pages",
    "remove-account-dialog",
    "ui-prefs-persistence"
)

$SelectedJourneys = @()
foreach ($j in $AllJourneys) {
    if ($SkipLeakCheck -and $j -eq "leak-check") { continue }
    if ($Filter.Count -eq 0) {
        $SelectedJourneys += $j
        continue
    }
    $matched = $false
    foreach ($pat in $Filter) {
        if ($j -ilike $pat) {
            $matched = $true
            break
        }
    }
    if ($matched) { $SelectedJourneys += $j }
}

if ($SelectedJourneys.Count -eq 0) {
    Write-Host "No Windows UI test journeys matched filter: $($Filter -join ', ')" -ForegroundColor Red
    Write-Host "Available journeys: $($AllJourneys -join ', ')"
    exit 1
}

# Isolated temp data directory and dedicated cua-driver session.
$DataDir = Join-Path $env:TEMP "jolta-win-uitests-$PID"
$Session = "jolta-uitests-$PID"
$script:LaunchedPid = $null
$script:MainWindowId = $null
$script:DataSeeded = $false

# ---------------------------------------------------------------------------
# Safe cua-driver wrapper with hard 8-second timeout
# ---------------------------------------------------------------------------
function Invoke-CuaDriver {
    param(
        [Parameter(Mandatory)][string]$Tool,
        [hashtable]$Arguments = @{},
        [int]$TimeoutMs = 8000
    )

    $json = if ($Arguments.Count -eq 0) { "{}" } else { $Arguments | ConvertTo-Json -Compress -Depth 10 }
    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $script:CuaDriverPath
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true
    [void]$psi.ArgumentList.Add("call")
    [void]$psi.ArgumentList.Add($Tool)
    [void]$psi.ArgumentList.Add($json)

    $proc = [System.Diagnostics.Process]::new()
    $proc.StartInfo = $psi
    try {
        if (-not $proc.Start()) {
            throw "Failed to start cua-driver for '$Tool'"
        }
        $stdoutTask = $proc.StandardOutput.ReadToEndAsync()
        $stderrTask = $proc.StandardError.ReadToEndAsync()

        if (-not $proc.WaitForExit($TimeoutMs)) {
            try { $proc.Kill($true) } catch { }
            throw "cua-driver call '$Tool' timed out after ${TimeoutMs}ms"
        }

        [void]$stdoutTask.Wait(1000)
        [void]$stderrTask.Wait(1000)
        $stdout = if ($stdoutTask.IsCompleted) { $stdoutTask.Result } else { "" }
        $stderr = if ($stderrTask.IsCompleted) { $stderrTask.Result } else { "" }

        if ($proc.ExitCode -ne 0) {
            $detail = (@($stderr, $stdout) | Where-Object { $_ -and $_.Trim().Length -gt 0 }) -join "`n"
            throw "cua-driver call '$Tool' exited $($proc.ExitCode): $detail"
        }

        if ([string]::IsNullOrWhiteSpace($stdout)) {
            return $null
        }
        return ($stdout | ConvertFrom-Json)
    }
    finally {
        $proc.Dispose()
    }
}

function Get-WindowStateSafe {
    param(
        [Parameter(Mandatory)][long]$WindowId,
        [int]$MaxElements = 1000,
        [int]$WalkTimeoutMs = 4000
    )

    $state = Invoke-CuaDriver -Tool "get_window_state" -Arguments @{
        pid                = [int]$script:LaunchedPid
        window_id          = [long]$WindowId
        include_screenshot = $false
        tree_format        = "markdown"
        max_elements       = $MaxElements
        timeout_ms         = $WalkTimeoutMs
        session            = $Session
    }
    if (-not $state -or -not ($state.PSObject.Properties['tree_markdown'])) {
        throw "get_window_state returned no tree_markdown for window $WindowId"
    }
    return $state
}

function Find-TreeToken {
    param(
        [Parameter(Mandatory)]$State,
        [Parameter(Mandatory)][string]$Pattern,
        [string]$RequireRole = "",
        [switch]$Invokable
    )

    $snapshotId = [string]$State.snapshot_id
    if ([string]::IsNullOrWhiteSpace($snapshotId)) {
        return $null
    }
    $lines = ([string]$State.tree_markdown) -split "`r?`n"
    $parsed = @()
    foreach ($line in $lines) {
        if ($line -match '^(\s*)(?:-\s*)?\[(\d+)\]\s*(.*)$') {
            $parsed += [pscustomobject]@{
                Indent    = $Matches[1].Length
                Row       = $Matches[2]
                Rest      = $Matches[3]
                CanInvoke = ($Matches[3] -match 'actions=\[[^\]]*invoke')
            }
        }
    }

    for ($i = 0; $i -lt $parsed.Count; $i++) {
        $item = $parsed[$i]
        if ($RequireRole -and ($item.Rest -notmatch $RequireRole)) {
            continue
        }
        if ($item.Rest -notmatch $Pattern) {
            continue
        }
        if (-not $Invokable -or $item.CanInvoke) {
            return "${snapshotId}:$($item.Row)"
        }
        # Match landed on a non-invokable child (e.g. Text inside a composite Button);
        # walk up to its nearest enclosing invokable ancestor.
        $childIndent = $item.Indent
        for ($j = $i - 1; $j -ge 0; $j--) {
            if ($parsed[$j].Indent -lt $childIndent) {
                if ($parsed[$j].CanInvoke) {
                    return "${snapshotId}:$($parsed[$j].Row)"
                }
                $childIndent = $parsed[$j].Indent
            }
        }
    }
    return $null
}

function Assert-TreeMatches {
    param(
        [Parameter(Mandatory)]$State,
        [Parameter(Mandatory)][string]$Pattern,
        [Parameter(Mandatory)][string]$Description
    )

    $md = [string]$State.tree_markdown
    if ($md -notmatch $Pattern) {
        $preview = ($md -split "`r?`n" | Select-Object -First 40) -join "`n"
        throw "Expected $Description (pattern: $Pattern) in UIA tree.`nTree preview:`n$preview"
    }
}

function Wait-TreeCondition {
    param(
        [Parameter(Mandatory)][long]$WindowId,
        [Parameter(Mandatory)][string]$Pattern,
        [Parameter(Mandatory)][string]$Description,
        [int]$TimeoutSec = 10,
        [int]$PollMs = 300
    )

    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    $lastState = $null
    while ((Get-Date) -lt $deadline) {
        try {
            $lastState = Get-WindowStateSafe -WindowId $WindowId
            if (([string]$lastState.tree_markdown) -match $Pattern) {
                return $lastState
            }
        }
        catch {
            # Transient window transition; retry until deadline.
        }
        Start-Sleep -Milliseconds $PollMs
    }
    $preview = if ($lastState) { (([string]$lastState.tree_markdown) -split "`r?`n" | Select-Object -First 40) -join "`n" } else { "<no tree>" }
    throw "Timed out after ${TimeoutSec}s waiting for $Description (pattern: $Pattern).`nTree preview:`n$preview"
}

function Click-TreeElement {
    param(
        [Parameter(Mandatory)][long]$WindowId,
        [Parameter(Mandatory)][string]$Pattern,
        [Parameter(Mandatory)][string]$Description,
        [string]$RequireRole = "",
        $State = $null
    )

    if (-not $State) {
        $State = Get-WindowStateSafe -WindowId $WindowId
    }
    $token = Find-TreeToken -State $State -Pattern $Pattern -RequireRole $RequireRole -Invokable
    if (-not $token) {
        $State = Wait-TreeCondition -WindowId $WindowId -Pattern $Pattern -Description $Description -TimeoutSec 6
        $token = Find-TreeToken -State $State -Pattern $Pattern -RequireRole $RequireRole -Invokable
    }
    if (-not $token) {
        throw "Could not resolve element_token for $Description (pattern: $Pattern)"
    }
    $res = Invoke-CuaDriver -Tool "click" -Arguments @{
        element_token = $token
        delivery_mode = "background"
        session       = $Session
    }
    return $res
}

function Send-KeyToWindow {
    param(
        [Parameter(Mandatory)][long]$WindowId,
        [Parameter(Mandatory)][string]$Key,
        [string]$ElementToken = ""
    )

    $argsMap = @{
        key           = $Key
        delivery_mode = "background"
        session       = $Session
    }
    if ($ElementToken) {
        $argsMap.element_token = $ElementToken
    } else {
        $argsMap.pid = [int]$script:LaunchedPid
        $argsMap.window_id = [long]$WindowId
    }
    return Invoke-CuaDriver -Tool "press_key" -Arguments $argsMap
}

function Find-ProcessWindow {
    param(
        [Parameter(Mandatory)][string]$TitlePattern,
        [int]$TimeoutSec = 10,
        [int]$PollMs = 250
    )

    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    $lastErr = ""
    while ((Get-Date) -lt $deadline) {
        try {
            $lw = Invoke-CuaDriver -Tool "list_windows" -Arguments @{
                pid     = [int]$script:LaunchedPid
                session = $Session
            }
            $wins = @($lw.windows)
            foreach ($w in $wins) {
                if ($w.title -and ([string]$w.title -match $TitlePattern)) {
                    return $w
                }
            }
        }
        catch {
            $lastErr = $_.Exception.Message
        }
        Start-Sleep -Milliseconds $PollMs
    }
    $suffix = if ($lastErr) { " (last error: $lastErr)" } else { "" }
    throw "Timed out waiting for window matching '$TitlePattern' on PID $($script:LaunchedPid)$suffix"
}

# ---------------------------------------------------------------------------
# Isolated data seeding & app launch
# ---------------------------------------------------------------------------
function Initialize-TestData {
    if ($script:DataSeeded) { return }

    if (Test-Path $DataDir) {
        Remove-Item -Recurse -Force $DataDir
    }
    New-Item -ItemType Directory -Force -Path $DataDir | Out-Null

    & $Jolta --data-dir $DataDir dev local-account demo@example.invalid | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "jolta.exe failed to create local account demo@example.invalid (exit $LASTEXITCODE)"
    }

    # No-server Google and Microsoft accounts, for text that differs per provider.
    foreach ($seed in @(@("google@example.invalid", "gmail"), @("work@example.invalid", "graph"))) {
        & $Jolta --data-dir $DataDir dev local-account $seed[0] --kind $seed[1] | Out-Null
        if ($LASTEXITCODE -ne 0) {
            throw "jolta.exe failed to create local $($seed[1]) account $($seed[0]) (exit $LASTEXITCODE)"
        }
    }

    $fixtures = @(
        (Join-Path $Root "apple\JoltaUITests\Fixtures\19-centered-layout.eml"),
        (Join-Path $Root "apple\JoltaUITests\Fixtures\20-links.eml"),
        (Join-Path $Root "tests\fixtures\hostile.eml")
    )
    foreach ($f in $fixtures) {
        if (-not (Test-Path $f)) {
            throw "Missing required test fixture: $f"
        }
        & $Jolta --data-dir $DataDir import demo@example.invalid inbox $f | Out-Null
        if ($LASTEXITCODE -ne 0) {
            throw "jolta.exe failed to import fixture $f (exit $LASTEXITCODE)"
        }
    }

    $script:DataSeeded = $true
}

function Ensure-AppLaunched {
    if ($null -ne $script:LaunchedPid -and $null -ne $script:MainWindowId) {
        $alive = Get-Process -Id $script:LaunchedPid -ErrorAction SilentlyContinue
        if ($alive -and -not $alive.HasExited) {
            return
        }
    }

    Initialize-TestData

    $launch = Invoke-CuaDriver -Tool "launch_app" -Arguments @{
        path                 = $App
        additional_arguments = @("--data-dir", $DataDir)
        session              = $Session
    }
    if (-not $launch -or -not $launch.pid) {
        throw "launch_app did not return a PID for $App"
    }
    $script:LaunchedPid = [int]$launch.pid

    $win = $null
    if ($launch.PSObject.Properties['windows'] -and $launch.windows) {
        $win = @($launch.windows) | Where-Object { $_.title -match '^Jolta$' -or $_.title -match 'Jolta' } | Select-Object -First 1
    }
    if (-not $win) {
        $win = Find-ProcessWindow -TitlePattern 'Jolta' -TimeoutSec 15
    }
    $script:MainWindowId = [long]$win.window_id

    # Wait until the top toolbar controls materialize in UIA.
    [void](Wait-TreeCondition -WindowId $script:MainWindowId -Pattern 'MailModeButton' -Description 'main window UIA controls' -TimeoutSec 15)
}

function Stop-LaunchedApp {
    if ($null -ne $script:LaunchedPid) {
        try {
            $proc = Get-Process -Id $script:LaunchedPid -ErrorAction SilentlyContinue
            if ($proc -and -not $proc.HasExited) {
                Stop-Process -Id $script:LaunchedPid -Force -ErrorAction SilentlyContinue
                [void]$proc.WaitForExit(3000)
            }
        }
        catch { }
        $script:LaunchedPid = $null
        $script:MainWindowId = $null
    }
}

function Ensure-MailMode {
    Ensure-AppLaunched
    $state = Get-WindowStateSafe -WindowId $script:MainWindowId
    if (([string]$state.tree_markdown) -match 'ViewMonthButton') {
        [void](Click-TreeElement -WindowId $script:MainWindowId -Pattern 'MailModeButton' -Description 'MailModeButton' -State $state)
        Start-Sleep -Milliseconds 300
    }
}

# ---------------------------------------------------------------------------
# Journey implementations
# ---------------------------------------------------------------------------
function Test-LeakCheck {
    $leakScript = Join-Path $Root "scripts\leak-check.ps1"
    if (-not (Test-Path $leakScript)) {
        throw "Missing $leakScript"
    }
    $output = & pwsh -NoProfile -File $leakScript -Configuration $Configuration -Platform $Platform -AppPath $App -JoltaPath $Jolta 2>&1
    $exitCode = $LASTEXITCODE
    $text = ($output | Out-String).Trim()
    if ($exitCode -ne 0) {
        throw "leak-check.ps1 failed with exit code ${exitCode}:`n$text"
    }
    if ($text -notmatch '0 requests reached') {
        throw "leak-check.ps1 did not report '0 requests reached':`n$text"
    }
}

function Test-LaunchAndOpen {
    Ensure-AppLaunched
    try {
        $state = Get-WindowStateSafe -WindowId $script:MainWindowId

        Assert-TreeMatches -State $state -Pattern 'MailModeButton'     -Description 'MailModeButton'
        Assert-TreeMatches -State $state -Pattern 'CalendarModeButton' -Description 'CalendarModeButton'
        Assert-TreeMatches -State $state -Pattern 'ComposeButton'      -Description 'ComposeButton'
        Assert-TreeMatches -State $state -Pattern 'SettingsButton'     -Description 'SettingsButton'

        # Press Return to open the first message and verify window remains responsive.
        [void](Send-KeyToWindow -WindowId $script:MainWindowId -Key "return")
        Start-Sleep -Milliseconds 800

        $proc = Get-Process -Id $script:LaunchedPid -ErrorAction SilentlyContinue
        if (-not $proc -or $proc.HasExited) {
            throw "Jolta.exe exited unexpectedly after opening first message"
        }
        if (-not $proc.Responding) {
            throw "Jolta.exe became unresponsive after opening first message"
        }

        $win = Find-ProcessWindow -TitlePattern 'Jolta' -TimeoutSec 5
        if (-not $win -or -not $win.bounds -or $win.bounds.width -le 0 -or $win.bounds.height -le 0) {
            throw "Jolta main window missing or invalid bounds after pressing Return"
        }
    }
    finally {
        # Close this instance after opening WebView2 so Chromium's UIA subtree
        # does not interfere with BuildUpdatedCache in subsequent journeys.
        Stop-LaunchedApp
    }
}

function Test-ComposeSetAsideAndResume {
    Ensure-MailMode

    # Open compose via ComposeButton ("New (C)").
    [void](Click-TreeElement -WindowId $script:MainWindowId -Pattern 'ComposeButton|New \(C\)' -Description 'ComposeButton')

    $composeState = Wait-TreeCondition -WindowId $script:MainWindowId `
        -Pattern 'SubjectBox|SaveCloseButton|SendButton|DiscardButton' `
        -Description 'compose pane opened' `
        -TimeoutSec 8

    # Wait briefly for ComposeControl's deferred focus setup, then send Escape
    # directly to the window (avoiding cross-process UIA SetFocus hangs on TextBox).
    Start-Sleep -Milliseconds 300
    [void](Send-KeyToWindow -WindowId $script:MainWindowId -Key "escape")

    $asideState = Wait-TreeCondition -WindowId $script:MainWindowId `
        -Pattern 'DraftAsideBar|DraftAsideResumeButton|Resume \(C\)' `
        -Description 'DraftAsideBar / DraftAsideResumeButton' `
        -TimeoutSec 8

    # Resume the set-aside draft, verify compose returns, then discard cleanly.
    [void](Click-TreeElement -WindowId $script:MainWindowId `
        -Pattern 'DraftAsideResumeButton|Resume \(C\)' `
        -Description 'DraftAsideResumeButton' `
        -State $asideState)

    $resumedState = Wait-TreeCondition -WindowId $script:MainWindowId `
        -Pattern 'DiscardButton|SubjectBox' `
        -Description 'resumed compose pane' `
        -TimeoutSec 8

    [void](Click-TreeElement -WindowId $script:MainWindowId `
        -Pattern 'DiscardButton' `
        -Description 'DiscardButton' `
        -State $resumedState)

    Start-Sleep -Milliseconds 300
}

function Test-CalendarMonthView {
    Ensure-MailMode

    [void](Click-TreeElement -WindowId $script:MainWindowId -Pattern 'CalendarModeButton' -Description 'CalendarModeButton')

    $calState = Wait-TreeCondition -WindowId $script:MainWindowId `
        -Pattern 'ViewMonthButton' `
        -Description 'Calendar mode ViewMonthButton' `
        -TimeoutSec 8

    [void](Click-TreeElement -WindowId $script:MainWindowId `
        -Pattern 'ViewMonthButton' `
        -Description 'ViewMonthButton' `
        -State $calState)

    Start-Sleep -Milliseconds 400
    $monthState = Get-WindowStateSafe -WindowId $script:MainWindowId

    Assert-TreeMatches -State $monthState -Pattern 'ViewDayButton'      -Description 'ViewDayButton'
    Assert-TreeMatches -State $monthState -Pattern 'ViewWorkWeekButton' -Description 'ViewWorkWeekButton'
    Assert-TreeMatches -State $monthState -Pattern 'ViewWeekButton'     -Description 'ViewWeekButton'
    Assert-TreeMatches -State $monthState -Pattern 'ViewMonthButton'    -Description 'ViewMonthButton'
    Assert-TreeMatches -State $monthState -Pattern 'ViewAgendaButton'   -Description 'ViewAgendaButton'
    Assert-TreeMatches -State $monthState -Pattern 'PeriodTitleText|TodayButton|PrevPeriodButton|NextPeriodButton' -Description 'calendar header controls'

    # Return to Mail mode cleanly for subsequent journeys.
    [void](Click-TreeElement -WindowId $script:MainWindowId -Pattern 'MailModeButton' -Description 'MailModeButton' -State $monthState)
    Start-Sleep -Milliseconds 300
}

function Test-SettingsPages {
    Ensure-MailMode

    [void](Click-TreeElement -WindowId $script:MainWindowId -Pattern 'SettingsButton' -Description 'SettingsButton')

    $settingsWin = Find-ProcessWindow -TitlePattern 'Jolta Settings' -TimeoutSec 10
    $settingsHwnd = [long]$settingsWin.window_id

    try {
        $genState = Wait-TreeCondition -WindowId $settingsHwnd `
            -Pattern 'Default reply' `
            -Description 'General settings page with Default reply' `
            -TimeoutSec 8

        # Assert grouped macOS-parity navigation tabs exist.
        foreach ($tab in @('General', 'Appearance', 'Accounts', 'Calendar', 'Sections', 'VIPs', 'Snippets', 'AI', 'Agents', 'Activity', 'About')) {
            Assert-TreeMatches -State $genState -Pattern $tab -Description "Settings nav tab '$tab'"
        }

        # Assert Default reply combo exists on General page.
        Assert-TreeMatches -State $genState -Pattern 'Text "Default reply"' -Description 'Default reply label'
        Assert-TreeMatches -State $genState -Pattern 'Text "Default reply"[^\r\n]*\r?\n[^\r\n]*\r?\n\s*(?:-\s*)?\[\d+\]\s*ComboBox' -Description 'Default reply ComboBox'

        # Switch to Calendar tab and verify Calendar settings load.
        [void](Click-TreeElement -WindowId $settingsHwnd `
            -Pattern '"Calendar"' `
            -RequireRole 'Button' `
            -Description 'Calendar settings nav tab' `
            -State $genState)

        $calSettingsState = Wait-TreeCondition -WindowId $settingsHwnd `
            -Pattern 'Accounts|On this PC only|Default length|Default calendar' `
            -Description 'Calendar settings content' `
            -TimeoutSec 8

        # Switch to AI tab and verify On this PC / Gemma 4 models section loads cleanly.
        [void](Click-TreeElement -WindowId $settingsHwnd `
            -Pattern '"AI"' `
            -RequireRole 'Button' `
            -Description 'AI settings nav tab' `
            -State $calSettingsState)

        $aiState = Wait-TreeCondition -WindowId $settingsHwnd `
            -Pattern 'On this PC' `
            -Description 'AI settings On this PC option' `
            -TimeoutSec 8

        # Select "On this PC" if Gemma 4 models section isn't expanded yet.
        if (([string]$aiState.tree_markdown) -notmatch 'Model on this PC|Gemma') {
            [void](Click-TreeElement -WindowId $settingsHwnd `
                -Pattern 'On this PC' `
                -Description 'On this PC provider button' `
                -State $aiState)
            $aiState = Wait-TreeCondition -WindowId $settingsHwnd `
                -Pattern 'Model on this PC|Gemma' `
                -Description 'On this PC / Gemma 4 models section' `
                -TimeoutSec 8
        }
        Assert-TreeMatches -State $aiState -Pattern 'Model on this PC|Gemma' -Description 'Gemma 4 local models section'
    }
    finally {
        # Close the Settings window cleanly so main window stays unobstructed.
        try {
            $closeState = Get-WindowStateSafe -WindowId $settingsHwnd
            $closeToken = Find-TreeToken -State $closeState -Pattern '"Close"'
            if ($closeToken) {
                [void](Invoke-CuaDriver -Tool "click" -Arguments @{
                    element_token = $closeToken
                    delivery_mode = "background"
                    session       = $Session
                })
            } else {
                [void](Send-KeyToWindow -WindowId $settingsHwnd -Key "escape")
            }
            Start-Sleep -Milliseconds 300
        }
        catch {
            # Ignore if already closed.
        }
    }
}

function Test-RemoveAccountDialog {
    Ensure-MailMode

    [void](Click-TreeElement -WindowId $script:MainWindowId -Pattern 'SettingsButton' -Description 'SettingsButton')
    $settingsWin = Find-ProcessWindow -TitlePattern 'Jolta Settings' -TimeoutSec 10
    $settingsHwnd = [long]$settingsWin.window_id

    # What each provider's removal does to Jolta's access there.
    $cases = @(
        @{ Address = 'google@example.invalid'; Expect = "revokes Jolta's access at Google, which signs the account out of Jolta on your other computers" },
        @{ Address = 'work@example.invalid'; Expect = 'Jolta stays signed in to this account on your other computers until you remove it there' },
        @{ Address = 'demo@example.invalid'; Expect = 'stored credentials for this account\.(?! [A-Z])' }
    )

    try {
        foreach ($case in $cases) {
            $address = [regex]::Escape($case.Address)
            [void](Click-TreeElement -WindowId $settingsHwnd -Pattern "`"$address`"" -RequireRole 'Button' -Description "$($case.Address) settings nav item")
            [void](Wait-TreeCondition -WindowId $settingsHwnd -Pattern 'Remove This Account' -Description "Remove card for $($case.Address)" -TimeoutSec 8)
            [void](Click-TreeElement -WindowId $settingsHwnd -Pattern 'Button "Remove This Account' -RequireRole 'Button' -Description 'Remove This Account button')

            $dialog = Wait-TreeCondition -WindowId $settingsHwnd -Pattern "Remove $address\?" -Description "remove dialog for $($case.Address)" -TimeoutSec 8
            try {
                Assert-TreeMatches -State $dialog -Pattern 'Mail stays on the server' -Description 'what removal keeps'
                Assert-TreeMatches -State $dialog -Pattern $case.Expect -Description "what removal does at the provider for $($case.Address)"
            }
            finally {
                # Never confirm: Cancel is the only button this journey presses.
                [void](Click-TreeElement -WindowId $settingsHwnd -Pattern '"Cancel"' -RequireRole 'Button' -Description 'Cancel button')
            }
            [void](Wait-TreeCondition -WindowId $settingsHwnd -Pattern "^(?![\s\S]*Remove $address\?)" -Description 'dialog closed' -TimeoutSec 6)
        }
    }
    finally {
        try { [void](Send-KeyToWindow -WindowId $settingsHwnd -Key "escape") } catch { }
        try {
            $closeState = Get-WindowStateSafe -WindowId $settingsHwnd
            $closeToken = Find-TreeToken -State $closeState -Pattern '"Close"'
            if ($closeToken) {
                [void](Invoke-CuaDriver -Tool "click" -Arguments @{ element_token = $closeToken; delivery_mode = "background"; session = $Session })
            }
            Start-Sleep -Milliseconds 300
        }
        catch { }
    }
}

function Test-UiPrefsPersistence {
    Ensure-MailMode

    [void](Click-TreeElement -WindowId $script:MainWindowId -Pattern 'DayPanelButton' -Description 'DayPanelButton')

    $prefsPath = Join-Path $DataDir "ui-prefs.json"
    $deadline = (Get-Date).AddSeconds(6)
    while ((Get-Date) -lt $deadline -and -not (Test-Path $prefsPath)) {
        Start-Sleep -Milliseconds 150
    }
    if (-not (Test-Path $prefsPath)) {
        throw "Expected $prefsPath to be written after toggling DayPanelButton"
    }

    $raw = Get-Content -Path $prefsPath -Raw
    $prefs = $raw | ConvertFrom-Json
    if ($null -eq $prefs) {
        throw "ui-prefs.json parsed as null"
    }

    foreach ($prop in @("ShowsDayPanel", "ListWidth", "DefaultReplyMode")) {
        if (-not $prefs.PSObject.Properties[$prop]) {
            throw "ui-prefs.json is missing required property '$prop'. Contents:`n$raw"
        }
    }
    if ($prefs.ShowsDayPanel -ne $true) {
        throw "Expected ShowsDayPanel to be true after toggling DayPanelButton on, got: $($prefs.ShowsDayPanel)"
    }
}

# ---------------------------------------------------------------------------
# Runner & cleanup
# ---------------------------------------------------------------------------
$JourneyMap = @{
    "leak-check"                   = { Test-LeakCheck }
    "launch-and-open"              = { Test-LaunchAndOpen }
    "compose-set-aside-and-resume" = { Test-ComposeSetAsideAndResume }
    "calendar-month-view"          = { Test-CalendarMonthView }
    "settings-pages"               = { Test-SettingsPages }
    "remove-account-dialog"        = { Test-RemoveAccountDialog }
    "ui-prefs-persistence"         = { Test-UiPrefsPersistence }
}

$passed = 0
$failed = 0
$results = @()

Write-Host "Running $($SelectedJourneys.Count) Windows UI journey(s) against $App"
Write-Host "Isolated data dir: $DataDir"

try {
    foreach ($name in $SelectedJourneys) {
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        try {
            & $JourneyMap[$name]
            $sw.Stop()
            $passed++
            $results += [pscustomobject]@{ Name = $name; Status = "PASS"; ElapsedMs = [int]$sw.ElapsedMilliseconds; Error = "" }
            Write-Host ("PASS  {0} ({1} ms)" -f $name, [int]$sw.ElapsedMilliseconds) -ForegroundColor Green
        }
        catch {
            $sw.Stop()
            $failed++
            $msg = $_.Exception.Message
            $results += [pscustomobject]@{ Name = $name; Status = "FAIL"; ElapsedMs = [int]$sw.ElapsedMilliseconds; Error = $msg }
            Write-Host ("FAIL  {0} ({1} ms): {2}" -f $name, [int]$sw.ElapsedMilliseconds, $msg) -ForegroundColor Red
        }
    }
}
finally {
    # Clean up ONLY our launched Jolta.exe PID, never pre-existing instances.
    Stop-LaunchedApp

    try {
        [void](Invoke-CuaDriver -Tool "end_session" -Arguments @{ session = $Session } -TimeoutMs 5000)
    }
    catch { }

    if (Test-Path $DataDir) {
        for ($attempt = 0; $attempt -lt 10; $attempt++) {
            try {
                Remove-Item -Recurse -Force $DataDir -ErrorAction Stop
                break
            }
            catch {
                Start-Sleep -Milliseconds 250
            }
        }
    }
}

Write-Host ""
Write-Host ("Summary: {0} passed, {1} failed (total {2})" -f $passed, $failed, ($passed + $failed))
if ($failed -gt 0) {
    exit 1
}
exit 0
