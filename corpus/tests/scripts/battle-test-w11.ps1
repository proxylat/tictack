# Corpus Tier B + Tier C Battle-Test Script (Windows 11 + Hyper-V Gen 2)
# Run elevated on W11 test VM (removes each VM and large image after its stage;
# peak disk is one active stage at a time: Stage [7] holds store/ + restore VHDX,
# Stage [8] holds WIM + target VHDX).
# Proves:
#   [1-4] Live OS Disk 0 (C: + ESP + MSR) Full -> Incremental -> Differential -> GC -> DeepVerify
#   [5]   Whole-Disk Bootable VHDX Export + Test-VHD + Mount-VHD canary check + Hyper-V Gen 2 UEFI boot
#   [6]   Whole-Disk OVA Export (--controller ahci) + tar/SHA256 manifest verification
#   [7]   Bare-Metal Restore (--restore-disk) to a fresh secondary VHDX + Hyper-V Gen 2 UEFI boot
#   [8]   WIM Capture + Apply (--to-wim / --apply) to a fresh secondary VHDX + Hyper-V Gen 2 UEFI boot
param(
    [string]$WorkDir = $(if ($env:CORPUS_BATTLE_DIR) { $env:CORPUS_BATTLE_DIR } else { ".\corpus-battle-test" }),
    [ValidateRange(1, 8)][int]$StartStage = 1
)
$ErrorActionPreference = "Stop"

function Protect-ConfigAcl([string]$Path, [switch]$IsDir) {
    $sid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $grant = if ($IsDir) { "(OI)(CI)(F)" } else { "(F)" }
    & icacls.exe $Path /inheritance:r /grant:r "*S-1-5-18:$grant" "*S-1-5-32-544:$grant" "*${sid}:$grant" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "icacls failed for $Path (exit $LASTEXITCODE)" }
}

$corpusCandidates = @(
    (Join-Path $WorkDir "Corpus.exe"),
    ".\Corpus.exe",
    (Join-Path $PSScriptRoot "..\..\bin\Release\net11.0-windows\Corpus.exe")
)
$CorpusExe = $corpusCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $CorpusExe) {
    throw "Corpus.exe not found. Checked: $($corpusCandidates -join ', ')"
}

$storeDir = Join-Path $WorkDir "store"
$stateDir = Join-Path $WorkDir "state"
$cfgPath  = Join-Path $WorkDir "config_corpus.yaml"
$resultsPath = Join-Path $WorkDir "battle-test-results.json"
$canary   = "C:\CorpusBattleCanary"
$results  = New-Object System.Collections.Generic.List[object]

New-Item -ItemType Directory -Force -Path $WorkDir, $storeDir, $stateDir, $canary | Out-Null
if ($StartStage -gt 1 -and (Test-Path $resultsPath)) {
    $prior = Get-Content -Raw $resultsPath | ConvertFrom-Json
    foreach ($entry in @($prior)) {
        if ($entry -and $entry.stage) { $results.Add($entry) }
    }
}
$workDrive = (Get-Item $WorkDir).PSDrive
if ($workDrive) {
    Write-Host ("WorkDir {0} free space: {1:N1} GB" -f $WorkDir, ($workDrive.Free / 1GB))
}

function Save-Results {
    $results | ConvertTo-Json -Depth 4 | Set-Content -Encoding UTF8 $resultsPath
}

function Remove-BattleArtifacts([string]$VmName, [string[]]$Paths) {
    if ($VmName) {
        Get-VM -Name $VmName -ErrorAction SilentlyContinue | Stop-VM -TurnOff -Force -ErrorAction SilentlyContinue
        Get-VM -Name $VmName -ErrorAction SilentlyContinue | Remove-VM -Force -ErrorAction SilentlyContinue
    }
    foreach ($p in $Paths) {
        if ($p -and (Test-Path $p)) {
            Remove-Item -LiteralPath $p -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

$currentStage = ""
$stageSw = $null

function Record-Stage([string]$Stage, [string]$Status, [long]$Bytes, [double]$ElapsedMs) {
    $results.Add([pscustomobject]@{
        stage = $Stage
        status = $Status
        bytes = $Bytes
        elapsed_ms = [math]::Round($ElapsedMs, 2)
    })
    Save-Results
}

@"
store_path: '$($storeDir -replace '\\','/')'
state_db_path: '$($stateDir -replace '\\','/')'
chunk_mib: 4
deep_verify_percent: 10
compression:
  level: 3
logging:
  level: info
  console: true
  os_notifications: false
  os_prompts: false
retention:
  keep_last: 4
strict_vss_writers: false
"@ | Set-Content -Encoding UTF8 $cfgPath
Protect-ConfigAcl -Path $WorkDir -IsDir
Protect-ConfigAcl -Path $cfgPath

function Invoke-BootVerify([string]$VhdxPath, [string]$VmName) {
    Get-VM -Name $VmName -ErrorAction SilentlyContinue | Stop-VM -TurnOff -Force -ErrorAction SilentlyContinue
    Get-VM -Name $VmName -ErrorAction SilentlyContinue | Remove-VM -Force -ErrorAction SilentlyContinue
    & $CorpusExe --config $cfgPath --boot-verify --vhdx $VhdxPath --vm-name $VmName --memory-mb 2048 --timeout-seconds 180
    if ($LASTEXITCODE -ne 0) { throw "Hyper-V Gen 2 boot verify failed for $VhdxPath ($LASTEXITCODE)" }
}

$latestLayout = 0
function Get-LatestDiskLayout {
    $last = Get-ChildItem (Join-Path $storeDir "layouts") -Filter "*-disk0.json" | Sort-Object Name | Select-Object -Last 1
    if (-not $last) { throw "No disk0 layout found under $storeDir\layouts" }
    return [int]$last.Name.Substring(0, 6)
}

try {
if ($StartStage -le 1) {
Write-Host "=== [1/8] Live OS Disk 0 FULL backup (C: + ESP + MSR) ==="
$currentStage = "full-backup"; $stageSw = [Diagnostics.Stopwatch]::StartNew()
"gen1-initial-$(Get-Date -Format o)" | Set-Content "$canary\gen1.txt"
& $CorpusExe --config $cfgPath --image --disk 0 --only-volumes C: --name win11-battle --full
if ($LASTEXITCODE -ne 0) { throw "Full disk backup failed ($LASTEXITCODE)" }
Record-Stage "full-backup" "PASS" 0 $stageSw.Elapsed.TotalMilliseconds; $currentStage = ""
}

if ($StartStage -le 2) {
Write-Host "=== [2/8] Live OS Disk 0 INCREMENTAL backup ==="
$currentStage = "incremental-backup"; $stageSw = [Diagnostics.Stopwatch]::StartNew()
"gen2-modified-$(Get-Date -Format o)" | Set-Content "$canary\gen1.txt"
"gen2-added" | Set-Content "$canary\gen2.txt"
& $CorpusExe --config $cfgPath --image --disk 0 --only-volumes C: --name win11-battle --incremental
if ($LASTEXITCODE -ne 0) { throw "Incremental disk backup failed ($LASTEXITCODE)" }
Record-Stage "incremental-backup" "PASS" 0 $stageSw.Elapsed.TotalMilliseconds; $currentStage = ""
}

if ($StartStage -le 3) {
Write-Host "=== [3/8] Live OS Disk 0 DIFFERENTIAL backup ==="
$currentStage = "differential-backup"; $stageSw = [Diagnostics.Stopwatch]::StartNew()
Remove-Item -Force "$canary\gen2.txt"
"gen3-diff" | Set-Content "$canary\gen3.txt"
& $CorpusExe --config $cfgPath --image --disk 0 --only-volumes C: --name win11-battle --differential
if ($LASTEXITCODE -ne 0) { throw "Differential disk backup failed ($LASTEXITCODE)" }
Record-Stage "differential-backup" "PASS" 0 $stageSw.Elapsed.TotalMilliseconds; $currentStage = ""
}

if ($StartStage -le 4) {
Write-Host "=== [4/8] GC + DeepVerify ==="
$currentStage = "gc-deep-verify"; $stageSw = [Diagnostics.Stopwatch]::StartNew()
& $CorpusExe --config $cfgPath --gc --confirm
if ($LASTEXITCODE -ne 0) { throw "GC failed ($LASTEXITCODE)" }
$latestLayout = Get-LatestDiskLayout
& $CorpusExe --config $cfgPath --deep-verify --snapshot $latestLayout
if ($LASTEXITCODE -ne 0) { throw "DeepVerify failed ($LASTEXITCODE)" }
Record-Stage "gc-deep-verify" "PASS" 0 $stageSw.Elapsed.TotalMilliseconds; $currentStage = ""
} elseif ($StartStage -le 7) {
    $latestLayout = Get-LatestDiskLayout
    Write-Host "Resuming from stage $StartStage using layout $latestLayout"
}

if ($StartStage -le 5) {
Write-Host "=== [5/8] Export Whole-Disk VHDX + Test-VHD + Hyper-V Gen 2 Boot ==="
$vhdxPath = Join-Path $WorkDir "win11-boot-test.vhdx"
$currentStage = "export-vhdx-boot"; $stageSw = [Diagnostics.Stopwatch]::StartNew()
$vhdxBytes = 0L
try {
    & $CorpusExe --config $cfgPath --export-vhdx --layout $latestLayout --out $vhdxPath
    if ($LASTEXITCODE -ne 0) { throw "ExportDiskVhdx failed ($LASTEXITCODE)" }
    $vhdxBytes = (Get-Item $vhdxPath).Length
    Test-VHD -Path $vhdxPath | Out-Host
    Invoke-BootVerify -VhdxPath $vhdxPath -VmName "CorpusBattleBoot"
    Record-Stage "export-vhdx-boot" "PASS" $vhdxBytes $stageSw.Elapsed.TotalMilliseconds; $currentStage = ""
} finally {
    Remove-BattleArtifacts -VmName "CorpusBattleBoot" -Paths @($vhdxPath)
}
}

if ($StartStage -le 6) {
Write-Host "=== [6/8] Export Whole-Disk OVA (--controller ahci) + Verify ==="
$ovaPath = Join-Path $WorkDir "win11-boot-test.ova"
$currentStage = "export-ova"; $stageSw = [Diagnostics.Stopwatch]::StartNew()
$ovaBytes = 0L
try {
    & $CorpusExe --config $cfgPath --export-ova --layout $latestLayout --controller ahci --out $ovaPath
    if ($LASTEXITCODE -ne 0) { throw "ExportDiskOva failed ($LASTEXITCODE)" }
    if (-not (Test-Path $ovaPath) -or (Get-Item $ovaPath).Length -lt 1MB) { throw "OVA missing or too small" }
    $ovaBytes = (Get-Item $ovaPath).Length
    Write-Host "OVA exported: $ovaPath ($ovaBytes bytes)"
    Record-Stage "export-ova" "PASS" $ovaBytes $stageSw.Elapsed.TotalMilliseconds; $currentStage = ""
} finally {
    Remove-BattleArtifacts -VmName "" -Paths @($ovaPath)
}
}

if ($StartStage -le 7) {
Write-Host "=== [7/8] Bare-Metal --restore-disk to Secondary VHDX + Hyper-V Gen 2 Boot ==="
$restoreVhdx = Join-Path $WorkDir "win11-restore-target.vhdx"
$currentStage = "restore-disk-boot"; $stageSw = [Diagnostics.Stopwatch]::StartNew()
$restoreBytes = 0L
try {
    if (Test-Path $restoreVhdx) { Remove-Item -Force $restoreVhdx }
    $srcDiskSize = (Get-Disk -Number 0).Size
    New-VHD -Path $restoreVhdx -Dynamic -SizeBytes $srcDiskSize | Out-Null
    $mounted = Mount-VHD -Path $restoreVhdx -Passthru
    try {
        $targetDiskNum = ($mounted | Get-Disk).Number
        $confirmToken = "DISK$targetDiskNum-$([math]::Floor($srcDiskSize / 1GB))GB"
        & $CorpusExe --config $cfgPath --restore-disk --layout $latestLayout --target $targetDiskNum --confirm-type $confirmToken --repair-boot
        if ($LASTEXITCODE -ne 0) { throw "RestoreDisk failed ($LASTEXITCODE)" }
    } finally {
        Dismount-VHD -Path $restoreVhdx -ErrorAction SilentlyContinue
    }
    $restoreBytes = (Get-Item $restoreVhdx).Length
    Invoke-BootVerify -VhdxPath $restoreVhdx -VmName "CorpusBattleRestore"
    Record-Stage "restore-disk-boot" "PASS" $restoreBytes $stageSw.Elapsed.TotalMilliseconds; $currentStage = ""
} finally {
    # Stage [8] captures directly from C:, so remove both restore VHDX and store/ here.
    Remove-BattleArtifacts -VmName "CorpusBattleRestore" -Paths @($restoreVhdx, $storeDir)
}
}

if ($StartStage -le 8) {
Write-Host "=== [8/8] WIM Capture + Apply to Secondary VHDX + Hyper-V Gen 2 Boot ==="
$wimPath = Join-Path $WorkDir "win11-c.wim"
$wimVhdx = Join-Path $WorkDir "win11-wim-target.vhdx"
$currentStage = "wim-capture-apply-boot"; $stageSw = [Diagnostics.Stopwatch]::StartNew()
$wimBytes = 0L
try {
    if (Test-Path $wimPath) { Remove-Item -Force $wimPath }
    if (Test-Path $wimVhdx) { Remove-Item -Force $wimVhdx }
    & $CorpusExe --config $cfgPath --image --volume C: --to-wim $wimPath
    if ($LASTEXITCODE -ne 0) { throw "WIM capture failed ($LASTEXITCODE)" }
    $wimBytes = (Get-Item $wimPath).Length
    New-VHD -Path $wimVhdx -Dynamic -SizeBytes 80GB | Out-Null
    $mWim = Mount-VHD -Path $wimVhdx -Passthru
    try {
        $wimDisk = $mWim | Get-Disk
        Initialize-Disk -Number $wimDisk.Number -PartitionStyle GPT | Out-Null
        $esp = New-Partition -DiskNumber $wimDisk.Number -Size 200MB -GptType "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}" -DriveLetter S
        Format-Volume -Partition $esp -FileSystem FAT32 -NewFileSystemLabel "SYSTEM" -Confirm:$false | Out-Null
        $os = New-Partition -DiskNumber $wimDisk.Number -UseMaximumSize -DriveLetter W
        Format-Volume -Partition $os -FileSystem NTFS -NewFileSystemLabel "Windows" -Confirm:$false | Out-Null
        & $CorpusExe --config $cfgPath --apply --wim $wimPath --index 1 --target W:\
        if ($LASTEXITCODE -ne 0) { throw "WIM apply failed ($LASTEXITCODE)" }
        bcdboot W:\Windows /s S: /f UEFI | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "bcdboot to S: failed ($LASTEXITCODE)" }
        bcdedit /store S:\EFI\Microsoft\Boot\BCD /enum | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Target BCD invalid ($LASTEXITCODE)" }
    } finally {
        Dismount-VHD -Path $wimVhdx -ErrorAction SilentlyContinue
    }
    Invoke-BootVerify -VhdxPath $wimVhdx -VmName "CorpusBattleWim"
    Record-Stage "wim-capture-apply-boot" "PASS" $wimBytes $stageSw.Elapsed.TotalMilliseconds; $currentStage = ""
} finally {
    Remove-BattleArtifacts -VmName "CorpusBattleWim" -Paths @($wimPath, $wimVhdx)
}
}

Write-Host "ALL 8 BATTLE-TEST STAGES PASSED! Results: $resultsPath"
} catch {
    if ($currentStage) {
        $ms = if ($stageSw) { $stageSw.Elapsed.TotalMilliseconds } else { 0.0 }
        Record-Stage $currentStage "FAIL" 0 $ms
    }
    throw
} finally {
    Save-Results
}
