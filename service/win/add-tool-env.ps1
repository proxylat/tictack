param(
    [Parameter(Position = 0)]
    [string]$Target
)
$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($Target)) {
    Write-Host "Usage: add-tool-env.bat <command-name-or-path>"
    Write-Host "  add-tool-env.bat py                          -- locate via PATH, add its dir"
    Write-Host "  add-tool-env.bat C:\tools\restic             -- add this directory"
    Write-Host "  add-tool-env.bat C:\tools\restic\restic.exe  -- add the exe's directory"
    exit 2
}

$arg = $Target.Trim().TrimEnd('"').Replace('/', '\')
$targetDir = $null
$toolName = $null

if ($arg.Contains('\')) {
    if (Test-Path -LiteralPath $arg -PathType Container) {
        $targetDir = (Get-Item -LiteralPath $arg).FullName
    } elseif (Test-Path -LiteralPath $arg -PathType Leaf) {
        $item = Get-Item -LiteralPath $arg
        $targetDir = $item.DirectoryName
        $toolName = $item.BaseName
    } else {
        Write-Error "path not found: $arg"
        exit 1
    }
} else {
    $cmd = Get-Command -Name $arg -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $cmd -or -not $cmd.Source) {
        Write-Error "'$arg' not found on PATH. Pass its full directory or executable path instead."
        exit 1
    }
    $targetDir = Split-Path -Parent $cmd.Source
    $toolName = $arg
}

if ($targetDir.Length -gt 3) {
    $targetDir = $targetDir.TrimEnd('\')
}
if (-not (Test-Path -LiteralPath $targetDir -PathType Container)) {
    Write-Error "not a directory: $targetDir"
    exit 1
}

$dirItem = Get-Item -LiteralPath $targetDir
if (($dirItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
    Write-Error "Refusing reparse point directory: $targetDir"
    exit 1
}

$acl = Get-Acl -LiteralPath $targetDir
$nonAdminSids = @('S-1-5-32-545', 'S-1-1-0', 'S-1-5-11')
$writeRights = [Security.AccessControl.FileSystemRights]'WriteData,AppendData,CreateFiles,ChangePermissions,TakeOwnership'
foreach ($rule in $acl.Access) {
    if ($rule.AccessControlType -ne [Security.AccessControl.AccessControlType]::Allow) { continue }
    $sid = $rule.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value
    if ($nonAdminSids -contains $sid -and (($rule.FileSystemRights -band $writeRights) -ne 0)) {
        Write-Error "Refusing user-writable directory for Machine PATH: $targetDir"
        exit 1
    }
}

$machinePath = [Environment]::GetEnvironmentVariable('Path', 'Machine')
if ([string]::IsNullOrEmpty($machinePath)) { $machinePath = '' }
$want = $targetDir.TrimEnd('\')
$existing = @($machinePath -split ';' | ForEach-Object { $_.Trim().TrimEnd('\') } | Where-Object { $_ -ne '' })
$alreadyPresent = $false
foreach ($entry in $existing) {
    if ([string]::Equals($entry, $want, [StringComparison]::OrdinalIgnoreCase)) {
        $alreadyPresent = $true
        break
    }
}

if (-not $alreadyPresent) {
    $newPath = $machinePath.TrimEnd(';')
    if ($newPath -ne '') { $newPath += ';' }
    $newPath += $targetDir
    [Environment]::SetEnvironmentVariable('Path', $newPath, 'Machine')
}

Add-Type -Namespace Win32 -Name EnvBroadcast -MemberDefinition @'
[DllImport("user32.dll", CharSet = CharSet.Auto)]
public static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, UIntPtr wParam, string lParam, uint fuFlags, uint uTimeout, out UIntPtr lpdwResult);
'@
$zero = [UIntPtr]::Zero
[Win32.EnvBroadcast]::SendMessageTimeout([IntPtr]0xffff, 0x1A, [UIntPtr]::Zero, 'Environment', 2, 5000, [ref]$zero) | Out-Null

$verifyPath = [Environment]::GetEnvironmentVariable('Path', 'Machine')
$verified = @($verifyPath -split ';' | ForEach-Object { $_.Trim().TrimEnd('\') }) | Where-Object { [string]::Equals($_, $want, [StringComparison]::OrdinalIgnoreCase) }
if (-not $verified) {
    Write-Error "verification failed: $targetDir is not on the machine PATH."
    exit 1
}

if ($toolName) {
    $oldPath = $env:Path
    try {
        $env:Path = $verifyPath
        $resolved = Get-Command -Name $toolName -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
        if (-not $resolved) {
            Write-Error "verification failed: '$toolName' does not resolve on the machine PATH."
            exit 1
        }
        Write-Host "Verified: '$toolName' resolves on the machine PATH."
    } finally {
        $env:Path = $oldPath
    }
}

Write-Host ""
if ($alreadyPresent) {
    Write-Host "Already present: $targetDir was on the machine PATH."
} else {
    Write-Host "Done: $targetDir added to the machine PATH."
}
Write-Host "Restart the TicTack service so jobs pick it up (env is snapshotted at start):"
Write-Host "  sc stop TicTackSv && sc start TicTackSv"
