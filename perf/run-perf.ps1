<#
CI + local performance & telemetry harness for TicTack and Corpus (Windows).
PowerShell 5.1+ compatible. Wires dotnet-counters, dotnet-gcstats, dotnet-gcdump,
dotnet-pstacks, dotnet-stack, OS thread snapshots, QueryProcessCycleTime,
Category=Perf tests, and static gates, then runs perf/summarize.py + perf/delta.py.
#>
[CmdletBinding()]
param(
    [ValidateSet('ci', 'lab')][string]$Mode = 'ci',
    [string]$OutDir = '',
    [string]$Baseline = ''
)
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$ts = Get-Date -Format 'yyyyMMdd-HHmmss'
if (-not $OutDir) { $OutDir = Join-Path $repoRoot "perf-out\$ts-$Mode" }
$jitDir = Join-Path $OutDir 'jit'
$aotDir = Join-Path $OutDir 'aot'
$aotBinDir = Join-Path $OutDir 'aot-bin'
New-Item -ItemType Directory -Force -Path $OutDir, $jitDir, $aotDir | Out-Null
if (-not $Baseline) { $Baseline = Join-Path $repoRoot 'perf\baselines\windows.json' }
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$bareDir = Join-Path $OutDir 'bare'
New-Item -ItemType Directory -Force -Path $bareDir | Out-Null
$workRoot = Join-Path $OutDir 'scratch'
New-Item -ItemType Directory -Force -Path $workRoot | Out-Null

$NativeStatsCs = @"
using System;
using System.Runtime.InteropServices;
public static class TicTackWinStats {
    [DllImport("kernel32.dll")] public static extern bool QueryProcessCycleTime(IntPtr hProcess, out ulong cycles);
    [StructLayout(LayoutKind.Sequential)] public struct IO_COUNTERS {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }
    [DllImport("kernel32.dll")] public static extern bool GetProcessIoCounters(IntPtr hProcess, out IO_COUNTERS counters);
}
"@
if (-not ([System.Management.Automation.PSTypeName]'TicTackWinStats').Type) {
    Add-Type -TypeDefinition $NativeStatsCs -ErrorAction SilentlyContinue
}

function Pick-Tool([string]$name) {
    if (Get-Command $name -ErrorAction SilentlyContinue) { return $name }
    if (Get-Command dnx -ErrorAction SilentlyContinue) { return "dnx $name" }
    return ''
}
function Invoke-Safe([string[]]$cmdParts, [string]$outFile = '', [int]$timeoutSec = 15) {
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $outTmp = $null
    $errTmp = $null
    try {
        $exe = $cmdParts[0]
        $rest = if ($cmdParts.Count -gt 1) { $cmdParts[1..($cmdParts.Count-1)] } else { @() }
        $spArgs = @{ FilePath = $exe; PassThru = $true; NoNewWindow = $true }
        if ($rest.Count -gt 0) { $spArgs.ArgumentList = $rest }
        if ($outFile) {
            $errTmp = "$outFile.err"
            $spArgs.RedirectStandardOutput = $outFile
            $spArgs.RedirectStandardError = $errTmp
        } else {
            $id = [guid]::NewGuid().ToString('N')
            $outTmp = Join-Path $workRoot "safe-$id.out"
            $errTmp = Join-Path $workRoot "safe-$id.err"
            $spArgs.RedirectStandardOutput = $outTmp
            $spArgs.RedirectStandardError = $errTmp
        }
        $proc = Start-Process @spArgs
        if ($proc -and -not $proc.WaitForExit($timeoutSec * 1000)) {
            try { $proc.Kill() } catch { }
        }
        if ($outFile -and $errTmp -and (Test-Path $errTmp)) {
            if ((Get-Item $errTmp).Length -gt 0) {
                Get-Content -Raw $errTmp | Add-Content -LiteralPath $outFile -ErrorAction SilentlyContinue
            }
        }
    } catch { }
    finally {
        if ($outTmp) { Remove-Item -LiteralPath $outTmp -Force -ErrorAction SilentlyContinue }
        if ($errTmp) { Remove-Item -LiteralPath $errTmp -Force -ErrorAction SilentlyContinue }
        $ErrorActionPreference = $prev
    }
}
$T_COUNTERS = Pick-Tool 'dotnet-counters'
$T_GCSTATS  = Pick-Tool 'dotnet-gcstats'
$T_GCDUMP   = Pick-Tool 'dotnet-gcdump'
$T_STACK    = Pick-Tool 'dotnet-stack'
$T_DUMP     = Pick-Tool 'dotnet-dump'
$T_SYMBOL   = Pick-Tool 'dotnet-symbol'
$T_CDB      = ''
foreach ($cand in @("${env:ProgramFiles(x86)}\Windows Kits\10\Debuggers\x64\cdb.exe", "$env:ProgramFiles\Windows Kits\10\Debuggers\x64\cdb.exe")) {
    if (Test-Path $cand) { $T_CDB = $cand; break }
}
if (-not $T_CDB) { $c = Get-Command cdb.exe -ErrorAction SilentlyContinue; if ($c) { $T_CDB = $c.Source } }

Write-Host '=== [1/5] Build Release (TicTack + Corpus) ==='
& dotnet restore (Join-Path $repoRoot 'src\TicTack.csproj') --locked-mode -v q --nologo | Out-Null
if ($LASTEXITCODE -ne 0) { throw "TicTack.csproj restore failed (exit $LASTEXITCODE)" }
$b1 = & dotnet build (Join-Path $repoRoot 'src\TicTack.csproj') -c Release --no-restore -v q --nologo 2>&1
$b1Exit = $LASTEXITCODE
$b1 | Out-File -LiteralPath (Join-Path $bareDir 'build-tictack.log')
if ($b1Exit -ne 0) { throw "TicTack.csproj build failed (exit $b1Exit; see $(Join-Path $bareDir 'build-tictack.log'))" }

& dotnet restore (Join-Path $repoRoot 'corpus\Corpus.csproj') --locked-mode -v q --nologo | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Corpus.csproj restore failed (exit $LASTEXITCODE)" }
$b2 = & dotnet build (Join-Path $repoRoot 'corpus\Corpus.csproj') -c Release --no-restore -v q --nologo 2>&1
$b2Exit = $LASTEXITCODE
$b2 | Out-File -LiteralPath (Join-Path $bareDir 'build-corpus.log')
if ($b2Exit -ne 0) { throw "Corpus.csproj build failed (exit $b2Exit; see $(Join-Path $bareDir 'build-corpus.log'))" }
$warnCount = @($b1 + $b2 | Where-Object { $_ -match ': warning [A-Z]{2,}\d+' }).Count
if ($warnCount -gt 0) {
    Write-Warning "$warnCount compiler warning(s) during Release build:"
    $b1 + $b2 | Where-Object { $_ -match ': warning [A-Z]{2,}\d+' } | ForEach-Object { Write-Warning $_ }
}

$jitExe = Join-Path $repoRoot 'src\bin\Release\net11.0-windows\TicTackSv.exe'
$cpExe = Join-Path $repoRoot 'corpus\bin\Release\net11.0-windows\Corpus.exe'
Write-Host '=== [1b/5] Publish Windows NativeAOT ==='
$srcLock = Join-Path $repoRoot 'src\packages.lock.json'
$srcLockBak = Join-Path $workRoot 'src.packages.lock.json.bak'
if (Test-Path $srcLock) { Copy-Item -LiteralPath $srcLock -Destination $srcLockBak -Force }
try {
    & dotnet publish (Join-Path $repoRoot 'src\TicTack.csproj') -p:PublishProfile=Aot -o $aotBinDir -v q --nologo > (Join-Path $bareDir 'build-tictack-aot.log') 2>&1
    if ($LASTEXITCODE -ne 0) { throw "NativeAOT publish failed (exit $LASTEXITCODE; see $(Join-Path $bareDir 'build-tictack-aot.log'))" }
} finally {
    if (Test-Path $srcLockBak) {
        Copy-Item -LiteralPath $srcLockBak -Destination $srcLock -Force
        Remove-Item -LiteralPath $srcLockBak -Force -ErrorAction SilentlyContinue
    }
}
$aotExe = Join-Path $aotBinDir 'TicTackSv.exe'
if (-not (Test-Path $aotExe)) { throw "NativeAOT binary missing: $aotExe" }

$isAotPass = $false
$testsFailed = 0
if ($Mode -ne 'lab') {
    $jitBareDir = Join-Path $jitDir 'bare'
    New-Item -ItemType Directory -Force -Path $jitBareDir | Out-Null
    Write-Host '=== [2/5] Category=Perf Tests (TicTack + Corpus) ==='
    & dotnet restore (Join-Path $repoRoot 'tests\TicTack.Tests.csproj') --locked-mode -v q --nologo | Out-Null
    if ($LASTEXITCODE -ne 0) { $testsFailed++ } else {
        & dotnet test (Join-Path $repoRoot 'tests\TicTack.Tests.csproj') -c Release --no-restore --filter 'Category=Perf' --logger 'console;verbosity=detailed' -- xunit.parallelizeTestCollections=false *> (Join-Path $jitBareDir 'tictack-perf-tests.log')
        if ($LASTEXITCODE -ne 0) { $testsFailed++ }
    }
    & dotnet restore (Join-Path $repoRoot 'corpus\tests\Corpus.Tests.csproj') --locked-mode -v q --nologo | Out-Null
    if ($LASTEXITCODE -ne 0) { $testsFailed++ } else {
        & dotnet test (Join-Path $repoRoot 'corpus\tests\Corpus.Tests.csproj') -c Release --no-restore --filter 'Category=Perf' --logger 'console;verbosity=detailed' -- xunit.parallelizeTestCollections=false *> (Join-Path $jitBareDir 'corpus-perf-tests.log')
        if ($LASTEXITCODE -ne 0) { $testsFailed++ }
    }
    foreach ($tlog in @((Join-Path $jitBareDir 'tictack-perf-tests.log'), (Join-Path $jitBareDir 'corpus-perf-tests.log'))) {
        if (Test-Path $tlog) {
            Select-String -LiteralPath $tlog -Pattern 'Passed!|Failed!|\[FAIL\]|\[SKIP\]' | ForEach-Object { Write-Host $_.Line }
        }
    }
    if ($testsFailed -gt 0) { Write-Warning "$testsFailed Category=Perf test command(s) failed (see $jitBareDir\*-perf-tests.log)" }
}

$workloads = New-Object System.Collections.Generic.List[object]
$cores = [Environment]::ProcessorCount

function Measure-Workload([string]$wid, [string]$target, [string]$name, [string]$phase, [long]$payloadBytes, [string]$exe, [string[]]$exeArgs, [int]$timeoutSec = 0, [string]$depth = 'full') {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $p = Start-Process -FilePath $exe -ArgumentList $exeArgs -PassThru -NoNewWindow `
        -RedirectStandardOutput (Join-Path $bareDir "$wid.stdout.log") `
        -RedirectStandardError (Join-Path $bareDir "$wid.stderr.log")
    $c0 = [uint64]0; $hasC0 = $false
    try { $hasC0 = [TicTackWinStats]::QueryProcessCycleTime($p.Handle, [ref]$c0) } catch { }
    $io0 = New-Object TicTackWinStats+IO_COUNTERS; $hasIo0 = $false
    try { $hasIo0 = [TicTackWinStats]::GetProcessIoCounters($p.Handle, [ref]$io0) } catch { }

    $prov = if ($target -eq 'TicTackSv') { 'System.Runtime,TicTack' } else { 'System.Runtime,Corpus' }
    $cProc = $null; $gProc = $null
    $countersFile = Join-Path $bareDir "$wid-counters.json"
    $gcstatsFile = Join-Path $bareDir "$wid-gcstats.txt"
    if ($T_COUNTERS) {
        $cParts = @($T_COUNTERS -split ' ') + @('collect', '-p', "$($p.Id)", '--counters', $prov, '--refresh-interval', '1', '--format', 'json', '--duration', '00:01:00', '-o', $countersFile)
        $cProc = Start-Process -FilePath $cParts[0] -ArgumentList $cParts[1..($cParts.Count-1)] -PassThru -NoNewWindow -RedirectStandardError (Join-Path $workRoot "$wid-counters.err") -ErrorAction SilentlyContinue
    }
    if ($depth -eq 'full' -and $T_GCSTATS) {
        $gParts = @($T_GCSTATS -split ' ') + @("$($p.Id)")
        $gProc = Start-Process -FilePath $gParts[0] -ArgumentList $gParts[1..($gParts.Count-1)] -PassThru -NoNewWindow -RedirectStandardOutput $gcstatsFile -ErrorAction SilentlyContinue
    }
    if ($depth -eq 'full' -and $Mode -eq 'lab' -and $T_GCDUMP) {
        $gdParts = @($T_GCDUMP -split ' ') + @('collect', '-p', "$($p.Id)", '-t', '15', '-o', (Join-Path $bareDir "$wid-base.gcdump"))
        Invoke-Safe $gdParts
    }

    $peakWs = 0L; $peakPriv = 0L; $peakThreads = 0; $peakHandles = 0; $stackDone = $false; $dumpDone = $false
    while (-not $p.WaitForExit(250)) {
        try {
            $p.Refresh()
            if ($p.WorkingSet64 -gt $peakWs) { $peakWs = $p.WorkingSet64 }
            if ($p.PrivateMemorySize64 -gt $peakPriv) { $peakPriv = $p.PrivateMemorySize64 }
            if ($p.Threads.Count -gt $peakThreads) { $peakThreads = $p.Threads.Count }
            if ($p.HandleCount -gt $peakHandles) { $peakHandles = $p.HandleCount }
        } catch { }
        if (-not $stackDone) {
            try {
                $tLines = @("TID STATE WAITREASON")
                foreach ($th in $p.Threads) { $tLines += ("{0} {1} {2}" -f $th.Id, $th.ThreadState, $th.WaitReason) }
                $tLines | Set-Content -LiteralPath (Join-Path $bareDir "$wid-threads.txt")
            } catch { }
            if ($depth -eq 'full' -and $T_STACK) {
                $stParts = @($T_STACK -split ' ') + @('report', '-p', "$($p.Id)")
                Invoke-Safe $stParts (Join-Path $bareDir "$wid-stack.txt")
            }
            $stackDone = $true
        }
        if ($Mode -eq 'lab' -and -not $dumpDone -and $T_DUMP) {
            $dmpPath = Join-Path $workRoot "$wid.dmp"
            Invoke-Safe (@($T_DUMP -split ' ') + @('collect', '-p', "$($p.Id)", '-o', $dmpPath))
            if (Test-Path $dmpPath) {
                if ($T_SYMBOL) { Invoke-Safe (@($T_SYMBOL -split ' ') + @($dmpPath)) }
                $dumpOut = Join-Path $bareDir "$wid-dump.txt"
                Invoke-Safe (@($T_DUMP -split ' ') + @('analyze', $dmpPath, '-c', 'clrthreads', '-c', 'syncblk', '-c', 'dumpheap -stat', '-c', 'exit')) $dumpOut
                if ($T_CDB -and ($isAotPass -or -not (Test-Path $dumpOut) -or (Select-String -LiteralPath $dumpOut -Pattern 'Unable to load|Failed to load|not a .NET' -Quiet))) {
                    Invoke-Safe @($T_CDB, '-z', $dmpPath, '-c', '~*k; q') (Join-Path $bareDir "$wid-cdb.txt")
                }
                Remove-Item -LiteralPath $dmpPath -Force -ErrorAction SilentlyContinue
            }
            $dumpDone = $true
        }
        if ($timeoutSec -gt 0 -and $sw.Elapsed.TotalSeconds -ge $timeoutSec) {
            try { $p.Kill() } catch { }
            break
        }
    }
    $sw.Stop()
    $outLog = Join-Path $bareDir "$wid.stdout.log"
    $errLog = Join-Path $bareDir "$wid.stderr.log"
    if ($timeoutSec -eq 0 -and $p.ExitCode -ne 0) {
        if (Test-Path $errLog) { Get-Content $errLog -Tail 30 | ForEach-Object { Write-Warning $_ } }
        if (Test-Path $outLog) { Get-Content $outLog -Tail 30 | ForEach-Object { Write-Warning $_ } }
        throw "Workload $wid ($target/$name) exited with code $($p.ExitCode)"
    }
    foreach ($wlog in @($outLog, $errLog)) {
        if (Test-Path $wlog) {
            Select-String -LiteralPath $wlog -Pattern '\[WRN\]|\[ERR\]' | Select-Object -First 10 | ForEach-Object { Write-Warning $_.Line }
        }
    }
    $c1 = [uint64]0; $cyclesDelta = $null
    try { if ($hasC0 -and [TicTackWinStats]::QueryProcessCycleTime($p.Handle, [ref]$c1)) { $cyclesDelta = [long]($c1 - $c0) } } catch { }
    $io1 = New-Object TicTackWinStats+IO_COUNTERS; $ioBytes = $null
    try {
        if ($hasIo0 -and [TicTackWinStats]::GetProcessIoCounters($p.Handle, [ref]$io1)) {
            $ioBytes = [double](($io1.ReadTransferCount - $io0.ReadTransferCount) + ($io1.WriteTransferCount - $io0.WriteTransferCount) + ($io1.OtherTransferCount - $io0.OtherTransferCount))
        }
    } catch { }
    $cpuSec = 0.0; try { $cpuSec = $p.TotalProcessorTime.TotalSeconds } catch { }
    if ($cProc) { try { Stop-Process -Id $cProc.Id -Force -ErrorAction SilentlyContinue } catch { } }
    if ($gProc) { try { Stop-Process -Id $gProc.Id -Force -ErrorAction SilentlyContinue } catch { } }

    # Prune empty/error-only artifacts (report warning first)
    if (Test-Path $countersFile) {
        try {
            $cj = Get-Content -Raw $countersFile | ConvertFrom-Json
            if (-not $cj.Events -or $cj.Events.Count -eq 0) {
                Write-Warning "$wid dotnet-counters captured 0 events (pruned)"
                Remove-Item -Force $countersFile -ErrorAction SilentlyContinue
            }
        } catch {
            Write-Warning "$wid dotnet-counters output invalid JSON (pruned)"
            Remove-Item -Force $countersFile -ErrorAction SilentlyContinue
        }
    }
    if ((Test-Path $gcstatsFile) -and -not (Select-String -LiteralPath $gcstatsFile -Pattern '^_______#' -Quiet)) {
        Write-Warning "$wid dotnet-gcstats produced no table (pruned)"
        Remove-Item -Force $gcstatsFile -ErrorAction SilentlyContinue
    }
    $stPath = Join-Path $bareDir "$wid-stack.txt"
    if ((Test-Path $stPath) -and (Select-String -LiteralPath $stPath -Pattern '^\[ERROR\]|Unable to connect|ServerErrorException|ServerNotAvailableException' -Quiet)) {
        Write-Warning "$wid dotnet-stack capture failed (pruned)"
        Remove-Item -Force $stPath -ErrorAction SilentlyContinue
    }
    $psPath = Join-Path $bareDir "$wid-pstacks.txt"
    if ((Test-Path $psPath) -and (Select-String -LiteralPath $psPath -Pattern '^Error:|Access to the path|unauthorized operation|Unhandled exception|not running' -Quiet)) {
        Write-Warning "$wid pstacks capture failed (pruned)"
        Remove-Item -Force $psPath -ErrorAction SilentlyContinue
    }
    foreach ($f in @("$wid.stdout.log", "$wid.stderr.log", "$wid-pstacks.txt", "$wid-stack.txt", "$wid-threads.txt", "$wid-base.gcdump")) {
        $fp = Join-Path $bareDir $f
        if ((Test-Path $fp) -and ((Get-Item $fp).Length -eq 0)) { Remove-Item -Force $fp -ErrorAction SilentlyContinue }
    }

    $ms = [math]::Round($sw.Elapsed.TotalMilliseconds, 2)
    Write-Host (" done ({0:N1}s, {1} MB WS, {2} threads)" -f ($ms / 1000.0), [math]::Round($peakWs / 1MB, 1), $peakThreads)
    $cpu1c = if ($ms -gt 0) { [math]::Round($cpuSec / ($ms / 1000.0) * 100.0, 2) } else { 0.0 }
    $mbps = if ($payloadBytes -gt 0 -and $ms -gt 0) { [math]::Round(($payloadBytes / 1MB) / ($ms / 1000.0), 1) } else { $null }
    $ioRate = if ($null -ne $ioBytes -and $ms -gt 0) { [math]::Round(($ioBytes / 1MB) / ($ms / 1000.0), 1) } else { $null }

    $workloads.Add([pscustomobject]@{
        id = $wid; target = $target; name = $name; phase = $phase;
        elapsed_ms = $ms; samples_ms = @($ms);
        cpu_1c_pct = $cpu1c; cpu_all_pct = [math]::Round($cpu1c / $cores, 2);
        cycles_delta = $cyclesDelta;
        private_mb = [math]::Round($peakPriv / 1MB, 1); peak_ws_mb = [math]::Round($peakWs / 1MB, 1);
        io_rate_mbps = $ioRate;
        handles = $peakHandles; threads = $peakThreads; mbps = $mbps
    })
}

function Protect-ConfigAcl([string]$Path, [switch]$IsDir) {
    $sid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $grant = if ($IsDir) { "(OI)(CI)(F)" } else { "(F)" }
    & icacls.exe $Path /inheritance:r /grant:r "*S-1-5-18:$grant" "*S-1-5-32-544:$grant" "*${sid}:$grant" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "icacls failed for $Path (exit $LASTEXITCODE)" }
}

function Parse-OptInt([string]$Val) {
    $n = 0
    if (-not [string]::IsNullOrWhiteSpace($Val) -and [int]::TryParse($Val, [ref]$n)) { return $n }
    return $null
}

function Invoke-PerfPass([string]$PassKind, [string]$PassDir, [string]$TtExe, [bool]$IncludeCorpus) {
    $script:isAotPass = ($PassKind -eq 'aot')
    $script:bareDir = Join-Path $PassDir 'bare'
    $script:workRoot = Join-Path $PassDir 'scratch'
    New-Item -ItemType Directory -Force -Path $PassDir, $script:bareDir, $script:workRoot | Out-Null
    Copy-Item -LiteralPath (Join-Path $OutDir 'bare\build-tictack.log') -Destination $script:bareDir -Force -ErrorAction SilentlyContinue
    if ($PassKind -eq 'jit') {
        Copy-Item -LiteralPath (Join-Path $OutDir 'bare\build-corpus.log') -Destination $script:bareDir -Force -ErrorAction SilentlyContinue
    } else {
        Copy-Item -LiteralPath (Join-Path $OutDir 'bare\build-tictack-aot.log') -Destination $script:bareDir -Force -ErrorAction SilentlyContinue
    }
    @{
        build_warnings = $warnCount
        tests_failed = $(if ($PassKind -eq 'jit') { $testsFailed } else { 0 })
        semgrep_findings = (Parse-OptInt $env:QUALITY_SEMGREP_FINDINGS)
        ast_grep_findings = (Parse-OptInt $env:QUALITY_AST_GREP_FINDINGS)
        ripwire_gating = (Parse-OptInt $env:QUALITY_RIPWIRE_GATING)
    } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $script:bareDir 'quality.json')
    $script:workloads = New-Object System.Collections.Generic.List[object]
    try {
        Write-Host "=== [4/5] ($PassKind) TicTack Idle + Active Max-Load ==="
        $ttIdle = Join-Path $script:workRoot 'tt-idle'
        New-Item -ItemType Directory -Force -Path "$ttIdle\src", "$ttIdle\dst", "$ttIdle\state" | Out-Null
        "sources:`n  - path: '$ttIdle\src'`n    destination: '$ttIdle\dst'`n    state_db_path: '$ttIdle\state'`nlogging:`n  level: warning`n  console: false`n  os_notifications: false`n  os_prompts: false`n" | Set-Content "$ttIdle\cfg.yaml"
        Protect-ConfigAcl -Path $ttIdle -IsDir
        Protect-ConfigAcl -Path "$ttIdle\cfg.yaml"
        $ttIdleSec = if ($Mode -eq 'lab') { 8 } else { 5 }
        $ttFiles = if ($Mode -eq 'lab') { 3000 } else { 500 }
        $ttDur = 'full'
        Measure-Workload 'tt-idle' 'TicTackSv' 'idle' 'idle' 0 $TtExe @('--cli', '--config', "$ttIdle\cfg.yaml") $ttIdleSec 'full'

        $ttDir = Join-Path $script:workRoot 'tt-load'
        New-Item -ItemType Directory -Force -Path "$ttDir\src", "$ttDir\dst", "$ttDir\state" | Out-Null
        $payload = [System.Text.Encoding]::ASCII.GetBytes(("TicTackMaxLoad0123456789ABCDEF`n" * 64))
        $step = [math]::Max(1, [int]($ttFiles / 20))
        for ($i = 0; $i -lt $ttFiles; $i++) {
            $sub = Join-Path $ttDir ("src\b{0:D3}" -f [int]($i / 500))
            if (-not (Test-Path $sub)) { New-Item -ItemType Directory -Force -Path $sub | Out-Null }
            [IO.File]::WriteAllBytes((Join-Path $sub ("f{0:D6}.dat" -f $i)), $payload)
            if ((($i + 1) % $step) -eq 0 -or ($i + 1) -eq $ttFiles) {
                $pct = [int](($i + 1) * 100 / $ttFiles)
                $bars = [int]($pct / 5)
                Write-Host ("`r  Fixture [{0}{1}] {2,3}% ({3}/{4})" -f ('#' * $bars), ('-' * (20 - $bars)), $pct, ($i + 1), $ttFiles) -NoNewline
            }
        }
        Write-Host ''
        $ttBytes = [long]$ttFiles * $payload.Length
        "sources:`n  - path: '$ttDir\src'`n    destination: '$ttDir\dst'`n    state_db_path: '$ttDir\state'`n    sync:`n      verification: date_and_size`n      durability: $ttDur`n      initial_sync_workers: 4`nlogging:`n  level: info`n  console: false`n  os_notifications: false`n  os_prompts: false`n" | Set-Content "$ttDir\cfg.yaml"
        Protect-ConfigAcl -Path $ttDir -IsDir
        Protect-ConfigAcl -Path "$ttDir\cfg.yaml"
        Measure-Workload 'tt-cold' 'TicTackSv' "cold-initial-$ttFiles" 'load' $ttBytes $TtExe @('--once', '--config', "$ttDir\cfg.yaml") 0 'full'
        Measure-Workload 'tt-warm' 'TicTackSv' "warm-noop-$ttFiles" 'load' 0 $TtExe @('--once', '--config', "$ttDir\cfg.yaml") 0 'light'

        if ($IncludeCorpus) {
            Write-Host "=== [5/5] ($PassKind) Corpus Max-Load ==="
            $cpMb = if ($Mode -eq 'lab') { 256 } else { 32 }
            $cpDir = Join-Path $script:workRoot 'corpus-load'
            New-Item -ItemType Directory -Force -Path "$cpDir\store", "$cpDir\state", "$cpDir\out" | Out-Null
            $rawPath = Join-Path $cpDir 'vol.raw'
            $fs = [IO.File]::Create($rawPath)
            try {
                $blk = New-Object byte[] 65536
                (New-Object Random 42).NextBytes($blk)
                for ($m = 0; $m -lt $cpMb * 16; $m++) { $fs.Write($blk, 0, $blk.Length) }
            } finally { $fs.Dispose() }
            $cpBytes = [long]$cpMb * 1MB
            "store_path: '$($cpDir -replace '\\','/')/store'`nstate_db_path: '$($cpDir -replace '\\','/')/state'`nchunk_mib: 4`ncompression:`n  level: 3`nlogging:`n  level: info`n  console: false`n  os_notifications: false`n  os_prompts: false`nretention:`n  keep_last: 2`n" | Set-Content "$cpDir\corpus.yaml"
            Protect-ConfigAcl -Path $cpDir -IsDir
            Protect-ConfigAcl -Path "$cpDir\corpus.yaml"
            Measure-Workload 'cp-full' 'Corpus' "image-full-${cpMb}MiB" 'load' $cpBytes $cpExe @('--config', "$cpDir\corpus.yaml", '--image', '--volume', $rawPath, '--name', 'bench', '--inline', '--full') 0 'full'
            $fsDirty = [IO.File]::Open($rawPath, [IO.FileMode]::Open, [IO.FileAccess]::Write)
            try {
                $fsDirty.Seek(4 * 1024 * 1024, [IO.SeekOrigin]::Begin) | Out-Null
                $dirtyBuf = [System.Text.Encoding]::ASCII.GetBytes(('DIRTY' * 1024))
                $fsDirty.Write($dirtyBuf, 0, $dirtyBuf.Length)
            } finally { $fsDirty.Dispose() }
            Measure-Workload 'cp-inc'    'Corpus' "image-inc-${cpMb}MiB"   'load' $cpBytes $cpExe @('--config', "$cpDir\corpus.yaml", '--image', '--volume', $rawPath, '--name', 'bench', '--inline', '--incremental') 0 'light'
            Measure-Workload 'cp-verify' 'Corpus' 'deep-verify'            'load' $cpBytes $cpExe @('--config', "$cpDir\corpus.yaml", '--deep-verify', '--snapshot', '2') 0 'light'
            Measure-Workload 'cp-vhdx'   'Corpus' "export-vhdx-${cpMb}MiB" 'load' $cpBytes $cpExe @('--config', "$cpDir\corpus.yaml", '--export-vhdx', '--snapshot', '2', '--out', "$cpDir\out\disk.vhdx") 0 'light'
            Measure-Workload 'cp-ova'    'Corpus' "export-ova-${cpMb}MiB"  'load' $cpBytes $cpExe @('--config', "$cpDir\corpus.yaml", '--export-ova',  '--snapshot', '2', '--out', "$cpDir\out\disk.ova") 0 'light'
            Measure-Workload 'cp-gc'     'Corpus' 'gc-prune'               'load' 0        $cpExe @('--config', "$cpDir\corpus.yaml", '--gc', '--confirm') 0 'light'
        }

        $script:workloads | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $script:bareDir 'workloads.json')
        @{ timestamp = $ts; os = 'windows'; cpus = $cores; mode = $Mode; runtime = $PassKind; pmu = 'hardware'; cache_dropped = $false } |
            ConvertTo-Json | Set-Content -LiteralPath (Join-Path $script:bareDir 'meta.json')

        & python (Join-Path $repoRoot 'perf\summarize.py') $PassDir | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "summarize.py ($PassKind) failed (exit $LASTEXITCODE)" }
        & python (Join-Path $repoRoot 'perf\delta.py') (Join-Path $PassDir 'perf-summary.json') $Baseline --mode $Mode | Out-Host
        return [int]$LASTEXITCODE
    } finally {
        Remove-Item -LiteralPath $script:workRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

$jitExit = 0
$aotExit = 0
try {
    $jitExit = Invoke-PerfPass -PassKind 'jit' -PassDir $jitDir -TtExe $jitExe -IncludeCorpus $true
    $aotExit = Invoke-PerfPass -PassKind 'aot' -PassDir $aotDir -TtExe $aotExe -IncludeCorpus $false
} finally {
    Remove-Item -LiteralPath $workRoot -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $aotBinDir -Recurse -Force -ErrorAction SilentlyContinue
}
if ($jitExit -ne 0 -or $aotExit -ne 0) { exit 1 }
exit 0
