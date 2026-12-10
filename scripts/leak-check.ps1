# Opens tests/fixtures/hostile.eml in the real Windows Jolta WinUI 3 reader and
# fails if any of its 25 remote resources reaches a local logging server.
#
#   scripts/leak-check.ps1
[CmdletBinding()]
param(
    [string]$Configuration = "Release",
    [string]$Platform = "ARM64",
    [string]$AppPath = "",
    [string]$JoltaPath = "",
    [int]$Port = 18080
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$Root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$ArchLower = $Platform.ToLowerInvariant()
$Rid = switch ($ArchLower) {
    "arm64" { "win-arm64" }
    "x64"   { "win-x64" }
    default { "win-$ArchLower" }
}
$Triple = switch ($ArchLower) {
    "arm64" { "aarch64-pc-windows-msvc" }
    "x64"   { "x86_64-pc-windows-msvc" }
    default { "aarch64-pc-windows-msvc" }
}
$App = if ($AppPath) { $AppPath } else { Join-Path $Root "windows\Jolta\bin\$Platform\$Configuration\net10.0-windows10.0.22621.0\$Rid\Jolta.exe" }
$Jolta = $JoltaPath
if (-not $Jolta) {
    $candidates = @(
        (Join-Path $Root "windows\Helpers\$ArchLower\jolta.exe"),
        (Join-Path $Root "target\$Triple\release\jolta.exe"),
        (Join-Path $Root "windows\Helpers\jolta.exe"),
        (Join-Path $Root "target\release\jolta.exe")
    )
    $Jolta = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
}

if (-not (Test-Path $App)) { throw "Build the Windows app first ($Configuration | $Platform): missing $App" }
if (-not $Jolta -or -not (Test-Path $Jolta)) { throw "Build jolta.exe first ($Platform): missing $Jolta" }

$DataDir = Join-Path $env:TEMP "jolta-win-leak"
if (Test-Path $DataDir) { Remove-Item -Recurse -Force $DataDir }
New-Item -ItemType Directory -Force -Path $DataDir | Out-Null

$LogPath = Join-Path $DataDir "leak-server.log"
$DonePath = Join-Path $DataDir "readerdebug.txt"

# Create a local account and import the 25-vector hostile newsletter fixture.
& $Jolta --data-dir $DataDir dev local-account leak@test.invalid | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Failed to create local account" }
& $Jolta --data-dir $DataDir import 1 inbox (Join-Path $Root "tests\fixtures\hostile.eml") | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Failed to import hostile.eml" }

# Pure-.NET local HTTP logging server on 127.0.0.1:$Port (no Python dependency).
$serverJob = Start-Job -ArgumentList $Port, $LogPath -ScriptBlock {
    param([int]$port, [string]$logFile)
    $listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, $port)
    $listener.Start()
    try {
        while ($true) {
            $client = $listener.AcceptTcpClient()
            try {
                $stream = $client.GetStream()
                $stream.ReadTimeout = 2000
                $reader = [System.IO.StreamReader]::new($stream, [System.Text.Encoding]::ASCII, $false, 1024, $true)
                $reqLine = $reader.ReadLine()
                $ua = ""
                while ($true) {
                    $hdr = $reader.ReadLine()
                    if ([string]::IsNullOrEmpty($hdr)) { break }
                    if ($hdr -match '^User-Agent:\s*(.*)$') { $ua = $Matches[1].Trim() }
                }
                if ($reqLine) {
                    Add-Content -Path $logFile -Value "`"$reqLine`" ua='$ua'"
                }
                $resp = [System.Text.Encoding]::ASCII.GetBytes("HTTP/1.1 404 Not Found`r`nContent-Length: 0`r`nConnection: close`r`n`r`n")
                $stream.Write($resp, 0, $resp.Length)
                $stream.Flush()
            }
            catch { }
            finally { $client.Close() }
        }
    }
    finally {
        $listener.Stop()
    }
}

try {
    Start-Sleep -Milliseconds 500
    try {
        Invoke-WebRequest -Uri "http://127.0.0.1:$Port/selftest" -TimeoutSec 2 -ErrorAction SilentlyContinue | Out-Null
    } catch { }

    if (-not (Test-Path $LogPath) -or -not ((Get-Content $LogPath -Raw) -match "selftest")) {
        throw "Logging server did not record selftest request on 127.0.0.1:$Port"
    }

    $proc = Start-Process -FilePath $App -ArgumentList @(
        "--data-dir", $DataDir,
        "--query", 'subject:"leak check"',
        "--leak-check", $DonePath
    ) -PassThru

    $deadline = (Get-Date).AddSeconds(30)
    while ((Get-Date) -lt $deadline -and -not $proc.HasExited) {
        Start-Sleep -Milliseconds 250
    }
    if (-not $proc.HasExited) {
        Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
        throw "FAIL: Jolta did not finish leak check within 30 seconds"
    }

    if (-not (Test-Path $DonePath)) {
        throw "FAIL: reader never wrote $DonePath"
    }
    $doneText = (Get-Content $DonePath -Raw).Trim()
    if ($doneText -notmatch "^finished") {
        throw "FAIL: reader did not finish cleanly: $doneText"
    }

    $hits = @(Get-Content $LogPath | Where-Object {
        $_ -and ($_ -notmatch "selftest") -and ($_ -notmatch '"GET / HTTP/1\.[01]" ua=''node''')
    })
    if ($hits.Count -gt 0) {
        Write-Host "FAIL: $($hits.Count) request(s) reached 127.0.0.1:${Port}:" -ForegroundColor Red
        $hits | ForEach-Object { Write-Host "  $_" }
        exit 1
    }

    Write-Host "PASS: hostile message rendered ($doneText), 0 requests reached 127.0.0.1:$Port" -ForegroundColor Green
}
finally {
    Stop-Job -Job $serverJob -ErrorAction SilentlyContinue
    Remove-Job -Job $serverJob -Force -ErrorAction SilentlyContinue
}
