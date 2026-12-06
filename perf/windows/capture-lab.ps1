<#
Windows Private Lab Collector (PowerShell 5.1 compatible):
  Defaults ON: WPR (General/Verbose/File + TicTack.wprp!TicTackEvents) + wpaexporter (10 CSVs)
    + Procmon (tic.pmc) + PerfView (/GCCollectOnly) + BenchmarkDotNet + plugintool + RAMMap
    + BOTH JIT and NativeAOT TicTack runs.
  Optional: -WithBattleTest (live C: VSS -> VHDX/OVA/WIM -> Hyper-V Gen 2 boot), -KeepEtl (for etw-mcp).
#>
[CmdletBinding()]
param(
    [ValidateSet('ci', 'lab')][string]$Mode = 'lab',
    [string]$OutDir = '',
    [string]$ToolsDir = $env:TICTACK_TOOLS_DIR,
    [string]$BattleWorkDir = $env:CORPUS_BATTLE_DIR,
    [string]$WprProfile = '',
    [switch]$WithBattleTest,
    [switch]$KeepEtl
)
$ErrorActionPreference = 'Stop'

# Auto-enable elevated Windows tests when running as Administrator.
if (([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    $env:TICTACK_ELEVATED_TESTS = '1'
}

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

$pmExe = if ($ToolsDir) { Join-Path $ToolsDir 'Procmon.exe' } else { '' }
if (-not $pmExe -or -not (Test-Path $pmExe)) { $c = Get-Command Procmon64.exe,Procmon.exe -ErrorAction SilentlyContinue | Select-Object -First 1; if ($c) { $pmExe = $c.Source } else { $pmExe = '' } }
$pmConfig = if ($ToolsDir) { Join-Path $ToolsDir 'tic.pmc' } else { '' }
$rammapExe = if ($ToolsDir) { Join-Path $ToolsDir 'RAMMap\RAMMap.exe' } else { '' }
if (-not $rammapExe -or -not (Test-Path $rammapExe)) { $c = Get-Command RAMMap64.exe,RAMMap.exe -ErrorAction SilentlyContinue | Select-Object -First 1; if ($c) { $rammapExe = $c.Source } else { $rammapExe = '' } }
$perfViewExe = if ($ToolsDir) { Join-Path $ToolsDir 'PerfView.exe' } else { '' }
if (-not $perfViewExe -or -not (Test-Path $perfViewExe)) { $perfViewExe = 'C:\tools\PerfView.exe' }
if (-not (Test-Path $perfViewExe)) { $c = Get-Command PerfView.exe -ErrorAction SilentlyContinue; if ($c) { $perfViewExe = $c.Source } else { $perfViewExe = '' } }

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
        & diskspd.exe -c256M -b64K -w100 -d10 -o8 -t2 -W0 "$spdDir\io.dat" > (Join-Path $bareDir 'diskspd.log') 2>&1
        Remove-Item -LiteralPath $spdDir -Recurse -Force -ErrorAction SilentlyContinue
    }

    # 1) JIT pass (TicTack + Corpus, with dotnet-dump + dotnet-symbol)
    $pubArgs = @{ Mode = $Mode; OutDir = $OutDir; SkipTests = $true; WithDump = $true }
    & (Join-Path $repoRoot 'perf\run-perf.ps1') @pubArgs

    # 2) NativeAOT pass (TicTackSv.exe --aot with EventSourceSupport=true + cdb.exe dump)
    $aotDir = Join-Path $OutDir 'aot-bin'
    $aotOut = Join-Path $OutDir 'aot'
    $prev = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    & dotnet publish (Join-Path $repoRoot 'src\TicTack.csproj') -p:PublishProfile=Aot -o $aotDir -v q --nologo > (Join-Path $bareDir 'build-tictack-aot.log') 2>&1
    $ErrorActionPreference = $prev
    $aotExe = Join-Path $aotDir 'TicTackSv.exe'
    if (Test-Path $aotExe) {
        $aotArgs = @{ Mode = $Mode; OutDir = $aotOut; SkipTests = $true; AotExe = $aotExe; WithDump = $true }
        & (Join-Path $repoRoot 'perf\run-perf.ps1') @aotArgs
    }

    # 3) BenchmarkDotNet microbenchmarks
    $prev = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    & dotnet run -c Release --project (Join-Path $repoRoot 'perf\benchmarks\TicTack.Benchmarks.csproj') -- --filter '*FilterBenchmarks*|*CorpusBenchmarks*' > (Join-Path $bareDir 'bdn.log') 2>&1
    $ErrorActionPreference = $prev

    if ($rammapExe -and (Test-Path $rammapExe)) {
        $rmp = Join-Path $OutDir 'lab.rmp'
        $prev = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
        & $rammapExe $rmp /accepteula *> $null
        $ErrorActionPreference = $prev
        if (Test-Path $rmp) {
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
            if (Test-Path $pmCsv) {
                & python (Join-Path $PSScriptRoot 'scrub.py') $pmCsv --no-pause
                Remove-Item -LiteralPath $pmCsv -Force -ErrorAction SilentlyContinue
            }
            Remove-Item -LiteralPath $pmPml -Force -ErrorAction SilentlyContinue
            Get-ChildItem $OutDir -Filter 'procmon-*.pml' -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
        }
    }

    if ($hasWpr -and $wprStarted) {
        $etl = Join-Path $OutDir 'lab.etl'
        & $wprExe -stop $etl -skipPdbGen -compress
        $wpaOut = Join-Path $OutDir 'wpa_csv'
        New-Item -ItemType Directory -Force -Path $wpaOut | Out-Null
        $wpaProf = Join-Path $PSScriptRoot 'Profilers.wpaProfile'
        if ((Test-Path $wpaExp) -and (Test-Path $wpaProf) -and (Test-Path $etl)) {
            & $wpaExp -i $etl -symbols -profile $wpaProf -outputfolder $wpaOut -prefix 'lab_'
            Get-ChildItem $wpaOut -Filter *.csv | Where-Object { $_.Name -notlike '*_redacted.csv' } | ForEach-Object {
                & python (Join-Path $PSScriptRoot 'scrub.py') $_.FullName --no-pause
                Remove-Item -LiteralPath $_.FullName -Force -ErrorAction SilentlyContinue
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

if ($WithBattleTest) {
    $btDir = if ($BattleWorkDir) { $BattleWorkDir } else { Join-Path $OutDir 'battle-test' }
    New-Item -ItemType Directory -Force -Path $btDir | Out-Null
    & dotnet publish (Join-Path $repoRoot 'corpus\Corpus.csproj') -c Release -r win-x64 --self-contained -o $btDir -v q --nologo
    $btSw = [Diagnostics.Stopwatch]::StartNew()
    & (Join-Path $repoRoot 'corpus\tests\scripts\battle-test-w11.ps1') -CorpusExe "$btDir\Corpus.exe" -WorkDir $btDir
    $btSw.Stop()
    @(@{
        id = 'w11-battle'; target = 'Corpus'; name = 'w11-full-vss-vhdx-ova-wim-restore-hyperv-boot';
        phase = 'load'; elapsed_ms = [math]::Round($btSw.Elapsed.TotalMilliseconds, 2);
        samples_ms = @([math]::Round($btSw.Elapsed.TotalMilliseconds, 2))
    }) | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $OutDir 'battle-test-w11-timings.json')
}

& python (Join-Path $repoRoot 'perf\summarize.py') $OutDir
& python (Join-Path $repoRoot 'perf\delta.py') (Join-Path $OutDir 'perf-summary.json') (Join-Path $repoRoot 'perf\baselines\lab-w11.json') --mode lab --auto-ratchet
