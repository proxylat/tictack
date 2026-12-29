#Requires -Version 5.1
<#
.SYNOPSIS
  Run Windows Application Verifier (appverif.exe) against TicTackSv.exe and Corpus.exe.
.DESCRIPTION
  Enables AppVerif Basics checks (Handles, Heaps, Locks, Memory, TLS), executes a real
  TicTackSv --once sync pass and Corpus --validate check, exports XML stop logs, and
  fails non-zero if any verifier stop was recorded. Always disables AppVerif in finally.
#>
[CmdletBinding()]
param(
    [string]$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path,
    [string]$OutDir = '',
    [int]$FileCount = 50
)

$ErrorActionPreference = 'Stop'

$appverif = Join-Path $env:SystemRoot 'System32\appverif.exe'
if (-not (Test-Path $appverif)) {
    throw "appverif.exe not found at $appverif (install Windows SDK Application Verifier)."
}

$ttExe = Join-Path $RepoRoot 'src\bin\Release\net11.0-windows\TicTackSv.exe'
$cpExe = Join-Path $RepoRoot 'corpus\bin\Release\net11.0-windows\Corpus.exe'
if (-not (Test-Path $ttExe)) { throw "Missing $ttExe - build Release first." }
if (-not (Test-Path $cpExe)) { throw "Missing $cpExe - build Release first." }

if ([string]::IsNullOrWhiteSpace($OutDir)) {
    $OutDir = Join-Path $RepoRoot 'perf-out\appverif'
}
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

$workDir = Join-Path $OutDir 'work'
$srcDir  = Join-Path $workDir 'src'
$dstDir  = Join-Path $workDir 'dst'
$dbDir   = Join-Path $workDir 'state'
$cpStore = Join-Path $workDir 'corpus-store'
if (Test-Path $workDir) { Remove-Item -Recurse -Force $workDir }
New-Item -ItemType Directory -Force -Path $srcDir, $dstDir, $dbDir, $cpStore | Out-Null

function Protect-ConfigAcl([string]$Path, [switch]$IsDir) {
    $sid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $grant = if ($IsDir) { "(OI)(CI)(F)" } else { "(F)" }
    & icacls.exe $Path /inheritance:r /grant:r "*S-1-5-18:$grant" "*S-1-5-32-544:$grant" "*${sid}:$grant" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "icacls failed for $Path (exit $LASTEXITCODE)" }
}

$rng = [Random]::new(42)
$buf = New-Object byte[] 4096
for ($i = 0; $i -lt $FileCount; $i++) {
    $rng.NextBytes($buf)
    [IO.File]::WriteAllBytes((Join-Path $srcDir ("f_{0:D4}.bin" -f $i)), $buf)
}

$ttCfg = Join-Path $workDir 'tictack.yaml'
@"
sources:
  - path: '$srcDir'
    destination: '$dstDir'
    state_db_path: '$dbDir'
    sync:
      verification: date_and_size
      durability: full
logging:
  level: info
  path: '$(Join-Path $workDir 'tictack.log')'
  console: false
  os_notifications: false
  os_prompts: false
"@ | Set-Content -Encoding UTF8 $ttCfg

$cpCfg = Join-Path $workDir 'corpus.yaml'
@"
store_path: '$cpStore'
state_db_path: '$dbDir'
chunk_mib: 4
compression:
  level: 3
  max_decompressed_mb: 16
logging:
  level: info
  path: '$(Join-Path $workDir 'corpus.log')'
  console: false
  os_notifications: false
  os_prompts: false
"@ | Set-Content -Encoding UTF8 $cpCfg
Protect-ConfigAcl -Path $workDir -IsDir
Protect-ConfigAcl -Path $ttCfg
Protect-ConfigAcl -Path $cpCfg

$targets = @('TicTackSv.exe', 'Corpus.exe')
$stops = 0

try {
    Write-Host '=== Enabling AppVerif (Handles Heaps Locks Memory TLS) ==='
    & $appverif -delete logs -for $targets | Out-Null
    & $appverif -enable Handles Heaps Locks Memory TLS -for $targets | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "appverif -enable failed with exit code $LASTEXITCODE" }

    Write-Host "=== Running TicTackSv --once ($FileCount files) under AppVerif ==="
    & $ttExe --config $ttCfg --once
    if ($LASTEXITCODE -ne 0) { throw "TicTackSv --once failed with exit code $LASTEXITCODE" }

    $synced = (Get-ChildItem -File $dstDir).Count
    if ($synced -ne $FileCount) { throw "Expected $FileCount synced files, found $synced" }

    Write-Host '=== Running Corpus --validate under AppVerif ==='
    & $cpExe --config $cpCfg --validate
    if ($LASTEXITCODE -ne 0) { throw "Corpus --validate failed with exit code $LASTEXITCODE" }

    foreach ($t in $targets) {
        $xmlPath = Join-Path $OutDir ("appverif-$t.xml")
        if (Test-Path $xmlPath) { Remove-Item -Force $xmlPath }
        $expOut = & $appverif -export log -for $t -with "to=$xmlPath" 2>&1
        $expExit = $LASTEXITCODE
        if (Test-Path $xmlPath) {
            [xml]$doc = Get-Content $xmlPath
            $entries = $doc.SelectNodes('//*[local-name()="logEntry"]')
            $count = if ($entries) { $entries.Count } else { 0 }
            Write-Host ("  {0}: {1} verifier stop(s)" -f $t, $count)
            $stops += $count
        } elseif ($expExit -ne 0) {
            throw ("appverif -export log failed for {0} (exit {1}): {2}" -f $t, $expExit, ($expOut -join ' '))
        } else {
            Write-Host ("  {0}: 0 verifier stop(s) (no log emitted)" -f $t)
        }
    }
}
finally {
    Write-Host '=== Disabling AppVerif ==='
    & $appverif -disable * -for $targets | Out-Null
    & $appverif -delete settings -for $targets | Out-Null
    if (Test-Path $workDir) { Remove-Item -Recurse -Force $workDir -ErrorAction SilentlyContinue }
}

if ($stops -gt 0) {
    throw "AppVerif recorded $stops verifier stop(s). Inspect XML logs in $OutDir."
}
Write-Host 'AppVerif PASS: 0 stops across TicTackSv.exe and Corpus.exe.'
