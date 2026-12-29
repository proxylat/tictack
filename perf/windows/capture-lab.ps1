<#
Windows Private Lab Collector (PowerShell 5.1 compatible):
  Defaults ON: WPR (General/Verbose/File + TicTack.wprp!TicTackEvents) + wpaexporter (10 CSVs)
    + Procmon (procmon.pmc or tic.pmc) + PerfView (/GCCollectOnly) + BenchmarkDotNet + plugintool + RAMMap
    + AppVerif (if installed) + BOTH JIT ($OutDir\jit) and NativeAOT ($OutDir\aot) TicTack runs
    + 8-stage W11 battle test (deletes each large image immediately after verification, keeping results/logs).
  Optional: -KeepEtl (for etw-mcp).
#>
[CmdletBinding()]
param(
    [ValidateSet('ci', 'lab')][string]$Mode = 'lab',
    [string]$OutDir = '',
    [string]$ToolsDir = $env:TICTACK_TOOLS_DIR,
    [string]$BattleWorkDir = $env:CORPUS_BATTLE_DIR,
    [string]$WprProfile = '',
    [switch]$KeepEtl,
    [switch]$SkipBattleTest
)
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$ts = Get-Date -Format 'yyyyMMdd-HHmmss'
if (-not $OutDir) { $OutDir = Join-Path $repoRoot "perf-out\$ts-lab-win" }
$bareDir = Join-Path $OutDir 'bare'
New-Item -ItemType Directory -Force -Path $OutDir, $bareDir | Out-Null

$wprExe = "$env:ProgramFiles\Windows Kits\10\Windows Performance Toolkit\wpr.exe"
if (-not (Test-Path $wprExe)) { $wprExe = "${env:ProgramFiles(x86)}\Windows Kits\10\Windows Performance Toolkit\wpr.exe" }
if (-not (Test-Path $wprExe)) { $c = Get-Command wpr.exe -ErrorAction SilentlyContinue; if ($c) { $wprExe = $c.Source } }
$hasWpr = [bool]($wprExe -and (Test-Path $wprExe))

$wpaExp = "$env:ProgramFiles\Windows Kits\10\Windows Performance Toolkit\wpaexporter.exe"
if (-not (Test-Path $wpaExp)) { $wpaExp = "${env:ProgramFiles(x86)}\Windows Kits\10\Windows Performance Toolkit\wpaexporter.exe" }

if (-not $ToolsDir -and (Test-Path 'D:\TOOLS-TESTS')) { $ToolsDir = 'D:\TOOLS-TESTS' }
$pmExe = if ($ToolsDir) { Join-Path $ToolsDir 'Procmon.exe' } else { '' }
if (-not $pmExe -or -not (Test-Path $pmExe)) { $c = Get-Command Procmon64.exe,Procmon.exe -ErrorAction SilentlyContinue | Select-Object -First 1; if ($c) { $pmExe = $c.Source } else { $pmExe = '' } }
$pmConfig = ''
if ($ToolsDir) {
    $pmConfig = @('procmon.pmc', 'tic.pmc') | ForEach-Object { Join-Path $ToolsDir $_ } | Where-Object { Test-Path $_ } | Select-Object -First 1
}
$rammapExe = if ($ToolsDir) { Join-Path $ToolsDir 'RAMMap\RAMMap.exe' } else { '' }
if (-not $rammapExe -or -not (Test-Path $rammapExe)) { $c = Get-Command RAMMap64.exe,RAMMap.exe -ErrorAction SilentlyContinue | Select-Object -First 1; if ($c) { $rammapExe = $c.Source } else { $rammapExe = '' } }
$perfViewExe = if ($ToolsDir) { Join-Path $ToolsDir 'PerfView.exe' } else { '' }
if (-not $perfViewExe -or -not (Test-Path $perfViewExe)) { $c = Get-Command PerfView.exe -ErrorAction SilentlyContinue; if ($c) { $perfViewExe = $c.Source } else { $perfViewExe = '' } }
if (-not $perfViewExe) { Write-Host 'SKIP: PerfView.exe not found (GCCollectOnly trace disabled).' }

$defaultWprp = Join-Path $PSScriptRoot 'TicTack.wprp'
$wprTmp = Join-Path $OutDir 'wpr-tmp'
New-Item -ItemType Directory -Force -Path $wprTmp | Out-Null
$origTemp = $env:TEMP; $origTmp = $env:TMP
$env:TEMP = $wprTmp; $env:TMP = $wprTmp
$wprStarted = $false
if ($hasWpr) {
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    & $wprExe -cancel *> $null
    if ($WprProfile -and (Test-Path $WprProfile)) {
        & $wprExe -start $WprProfile -filemode
    } else {
        $wprArgs = @(
            '-start', 'GeneralProfile',
            '-start', 'CPU',
            '-start', 'DiskIO',
            '-start', 'FileIO',
            '-start', 'Heap',
            '-start', 'VirtualAllocation',
            '-start', 'Handle',
            '-start', 'ReferenceSet',
            '-start', 'ResidentSet',
            '-start', 'DotNET'
        )
        if (Test-Path $defaultWprp) { $wprArgs += @('-start', "${defaultWprp}!TicTackEvents") }
        $wprArgs += '-filemode'
        & $wprExe @wprArgs
    }
    $wprStarted = ($LASTEXITCODE -eq 0)
    if (-not $wprStarted) { Write-Warning "wpr -start failed (exit $LASTEXITCODE); ETW capture disabled." }
    $ErrorActionPreference = $prevEap
}

$pvProc = $null
$pvZip = Join-Path $OutDir 'perfview.etl.zip'
if ($perfViewExe -and (Test-Path $perfViewExe)) {
    $pvArgs = @('/GCCollectOnly', '/AcceptEULA', '/nogui', '/NoNGenRundown', "/DataFile:$pvZip", '/MaxCollectSec:300', 'collect')
    $pvProc = Start-Process -FilePath $perfViewExe -ArgumentList $pvArgs -PassThru -WindowStyle Hidden
    Start-Sleep -Seconds 2
}

$pmPml = Join-Path $OutDir 'procmon.pml'
if ($pmExe -and (Test-Path $pmExe)) {
    & $pmExe /Terminate *> $null
    Start-Sleep -Seconds 1
    $pmArgs = @('/AcceptEula', '/Quiet', '/Minimized', '/BackingFile', $pmPml)
    if ($pmConfig -and (Test-Path $pmConfig)) { $pmArgs += @('/LoadConfig', $pmConfig) }
    Start-Process -FilePath $pmExe -ArgumentList $pmArgs -WindowStyle Hidden
    Start-Sleep -Seconds 2
}

try {
    if (Get-Command diskspd.exe -ErrorAction SilentlyContinue) {
        $spdDir = Join-Path $OutDir 'diskspd-tmp'
        New-Item -ItemType Directory -Force -Path $spdDir | Out-Null
        $spdLog = Join-Path $bareDir 'diskspd.log'
        & diskspd.exe -c256M -b64K -w100 -d10 -o8 -t2 -W0 "$spdDir\io.dat" > $spdLog 2>&1
        if ($LASTEXITCODE -ne 0) { Write-Warning "diskspd.exe failed (exit $LASTEXITCODE; see $spdLog)" }
        Remove-Item -LiteralPath $spdDir -Recurse -Force -ErrorAction SilentlyContinue
    } else {
        Write-Host 'SKIP: diskspd.exe not found.'
    }

    # 1) JIT ($OutDir\jit) + NativeAOT ($OutDir\aot) passes
    & (Join-Path $repoRoot 'perf\run-perf.ps1') -Mode $Mode -OutDir $OutDir -Baseline (Join-Path $repoRoot 'perf\baselines\lab-w11.json')
    if ($LASTEXITCODE -ne 0) { throw "run-perf.ps1 failed (exit $LASTEXITCODE)" }

    # 2) BenchmarkDotNet microbenchmarks
    $bdnLog = Join-Path $bareDir 'bdn.log'
    $prev = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    & dotnet run -c Release --project (Join-Path $repoRoot 'perf\benchmarks\TicTack.Benchmarks.csproj') -- --artifacts (Join-Path $bareDir 'bdn') --filter '*FilterBenchmarks*' '*CorpusBenchmarks*' > $bdnLog 2>&1
    $bdnExit = $LASTEXITCODE
    $ErrorActionPreference = $prev
    if ($bdnExit -ne 0) { throw "BenchmarkDotNet failed (exit $bdnExit; see $bdnLog)" }
    if ((Select-String -LiteralPath $bdnLog -Pattern 'returned 0 benchmarks|Declaring type must be unsealed|ValidationError' -Quiet)) {
        throw "BenchmarkDotNet had zero matches or validation errors (see $bdnLog)"
    }

    if ($rammapExe -and (Test-Path $rammapExe)) {
        $rmp = Join-Path $OutDir 'lab.rmp'
        $prev = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
        & $rammapExe $rmp /accepteula *> $null
        $rmpExit = $LASTEXITCODE
        $ErrorActionPreference = $prev
        if ($rmpExit -ne 0 -or -not (Test-Path $rmp)) {
            Write-Warning "RAMMap capture failed (exit $rmpExit)"
        } else {
            & python (Join-Path $PSScriptRoot 'scrub.py') $rmp --no-pause
            if (Test-Path "$rmp.redacted") {
                & python (Join-Path $PSScriptRoot 'mem_to_csv.py') "$rmp.redacted" --no-pause
            }
            Remove-Item -LiteralPath $rmp -Force -ErrorAction SilentlyContinue
        }
    }
}
finally {
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'

    if ($pvProc) {
        & $perfViewExe /AcceptEULA /nogui abort *> $null
        try { $pvProc.WaitForExit(15000) | Out-Null } catch { }
    }

    if ($pmExe -and (Test-Path $pmExe)) {
        & $pmExe /Terminate *> $null
        Start-Sleep -Seconds 2
        $pmCsv = Join-Path $OutDir 'procmon.csv'
        if (Test-Path $pmPml) {
            & $pmExe /AcceptEula /Quiet /Minimized /OpenLog $pmPml /SaveAs $pmCsv
            if ($LASTEXITCODE -ne 0 -or -not (Test-Path $pmCsv)) {
                Write-Warning "Procmon /SaveAs failed (exit $LASTEXITCODE); leaving $pmPml for inspection"
            } else {
                & python (Join-Path $PSScriptRoot 'scrub.py') $pmCsv --no-pause
                Remove-Item -LiteralPath $pmCsv -Force -ErrorAction SilentlyContinue
                Remove-Item -LiteralPath $pmPml -Force -ErrorAction SilentlyContinue
                Get-ChildItem $OutDir -Filter 'procmon-*.pml' -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
            }
        }
    }

    if ($hasWpr -and $wprStarted) {
        $etl = Join-Path $OutDir 'lab.etl'
        & $wprExe -stop $etl -skipPdbGen -compress
        if ($LASTEXITCODE -ne 0) { Write-Warning "wpr -stop failed (exit $LASTEXITCODE)" }
        $wpaOut = Join-Path $OutDir 'wpa_csv'
        New-Item -ItemType Directory -Force -Path $wpaOut | Out-Null
        $wpaProf = Join-Path $PSScriptRoot 'Profilers.wpaProfile'
        if ((Test-Path $wpaExp) -and (Test-Path $wpaProf) -and (Test-Path $etl)) {
            & $wpaExp -i $etl -symbols -ignorelostevents -profile $wpaProf -outputfolder $wpaOut -prefix 'lab_'
            if ($LASTEXITCODE -ne 0) { Write-Warning "wpaexporter exited $LASTEXITCODE" }
            $csvs = @(Get-ChildItem $wpaOut -Filter *.csv | Where-Object { $_.Name -notlike '*_redacted.csv' })
            if ($csvs.Count -eq 0) { Write-Warning "wpaexporter emitted 0 CSV files from $etl" }
            foreach ($csv in $csvs) {
                & python (Join-Path $PSScriptRoot 'scrub.py') $csv.FullName --no-pause
                Remove-Item -LiteralPath $csv.FullName -Force -ErrorAction SilentlyContinue
            }
        }
        if (Test-Path $etl) {
            $plugCli = Get-Command 'plugintool' -ErrorAction SilentlyContinue
            if ($plugCli) {
                & $plugCli.Source --help > (Join-Path $bareDir 'perf-plugins-cli.txt') 2>&1
            } elseif (Get-Command 'dnx' -ErrorAction SilentlyContinue) {
                & dnx Microsoft.Performance.Toolkit.Plugins.Cli@latest --yes -- --help > (Join-Path $bareDir 'perf-plugins-cli.txt') 2>&1
            }
        }
        if (-not $KeepEtl) {
            Remove-Item -LiteralPath $etl -Force -ErrorAction SilentlyContinue
        }
    }

    $env:TEMP = $origTemp; $env:TMP = $origTmp
    Remove-Item -LiteralPath $wprTmp -Recurse -Force -ErrorAction SilentlyContinue
    $ErrorActionPreference = $prevEap
}

$appVerifExe = Join-Path $env:SystemRoot 'System32\appverif.exe'
$appVerifScript = Join-Path $PSScriptRoot 'run-appverif.ps1'
if ((Test-Path $appVerifExe) -and (Test-Path $appVerifScript) -and
    (Test-Path (Join-Path $repoRoot 'src\bin\Release\net11.0-windows\TicTackSv.exe')) -and
    (Test-Path (Join-Path $repoRoot 'corpus\bin\Release\net11.0-windows\Corpus.exe'))) {
    & $appVerifScript -RepoRoot $repoRoot -OutDir (Join-Path $OutDir 'appverif')
    if ($LASTEXITCODE -ne 0) { throw "run-appverif.ps1 failed (exit $LASTEXITCODE)" }
}

if ($SkipBattleTest) {
    Write-Host 'SKIP: battle-test-w11.ps1 skipped via -SkipBattleTest.'
} else {
    $btDir = if ($BattleWorkDir) { $BattleWorkDir } else { Join-Path $OutDir 'battle-test' }
    New-Item -ItemType Directory -Force -Path $btDir | Out-Null
    $cpLock = Join-Path $repoRoot 'corpus\packages.lock.json'
    $cpLockBak = Join-Path $OutDir 'corpus.packages.lock.json.bak'
    if (Test-Path $cpLock) { Copy-Item -LiteralPath $cpLock -Destination $cpLockBak -Force }
    try {
        & dotnet publish (Join-Path $repoRoot 'corpus\Corpus.csproj') -c Release -r win-x64 --self-contained -o $btDir -v q --nologo
        if ($LASTEXITCODE -ne 0) { throw "Corpus publish for battle test failed (exit $LASTEXITCODE)" }
    } finally {
        if (Test-Path $cpLockBak) {
            Copy-Item -LiteralPath $cpLockBak -Destination $cpLock -Force
            Remove-Item -LiteralPath $cpLockBak -Force -ErrorAction SilentlyContinue
        }
    }
    $btSw = [Diagnostics.Stopwatch]::StartNew()
    & (Join-Path $repoRoot 'corpus\tests\scripts\battle-test-w11.ps1') -WorkDir $btDir
    if ($LASTEXITCODE -ne 0) { throw "battle-test-w11.ps1 failed (exit $LASTEXITCODE)" }
    $btSw.Stop()
    @(@{
        id = 'w11-battle'; target = 'Corpus'; name = 'w11-full-vss-vhdx-ova-wim-restore-hyperv-boot';
        phase = 'load'; elapsed_ms = [math]::Round($btSw.Elapsed.TotalMilliseconds, 2);
        samples_ms = @([math]::Round($btSw.Elapsed.TotalMilliseconds, 2))
    }) | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $OutDir 'battle-test-w11-timings.json')
}
