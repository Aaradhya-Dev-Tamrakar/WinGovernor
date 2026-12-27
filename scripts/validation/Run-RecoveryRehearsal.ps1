<#
.SYNOPSIS
Guided disposable-VM rehearsal, interrupted-operation, and endurance harness for WinGovernor (#141).

.DESCRIPTION
Coordinates baseline/mutated/restored snapshots with Invoke-WinGovernorSnapshot.ps1 and prints or runs
verification steps using scripts/validation/recovery_kit.py.
Mutating modes (SnapshotRehearsal, InterruptedOps) require -AllowSystemMutation and refuse physical hosts
unless -ForcePhysicalHost is explicitly passed.

.PARAMETER Mode
SnapshotRehearsal, InterruptedOps, Endurance, or QuietUninstall.

.PARAMETER OutputDir
Directory where snapshot JSON artifacts are written (use a host-shared folder for VM snapshot rehearsals).

.PARAMETER Hypervisor
Manual, HyperV, VirtualBox, or VMware. Determines the exact snapshot restore command emitted.

.PARAMETER VmName
Optional VM name or VMX path for hypervisor restore instructions.

.PARAMETER SnapshotName
Snapshot name to restore (default: wingovernor-clean).

.PARAMETER DiagnosticsExe
Optional path to WinGovernor.Diagnostics.exe for Endurance or snapshot memory/hang capture.

.PARAMETER DurationMinutes
Total endurance monitoring duration in minutes (default: 15).

.PARAMETER SampleIntervalSeconds
Interval between endurance checkpoints in seconds (default: 60).

.PARAMETER TargetExe
Optional path to WinGovernor.exe (or a synthetic stub executable/.cmd when -IsolatedFixture is set) for QuietUninstall mode.

.PARAMETER UninstallTimeoutSeconds
Maximum seconds to wait for --uninstall --quiet to exit without blocking on a modal dialog (default: 30).

.PARAMETER OriginalsRegistryPath
Registry path for Originals records during QuietUninstall rehearsal (default: HKLM:\SOFTWARE\WinGovernor\Originals).

.PARAMETER RetiredOriginalsKeyName
Synthetic unknown/retired Originals value name seeded before QuietUninstall to verify preservation.

.PARAMETER ExpectedExitCodes
Accepted process exit codes for QuietUninstall mode (default: @(0); use @(2) for portable/non-managed checks).

.PARAMETER IsolatedFixture
Runs QuietUninstall against caller-supplied isolated TargetExe and HKCU:\Software\WinGovernor_Test_*\Originals without requiring elevation or mutating machine state.

.PARAMETER AllowSystemMutation
Required safety flag for SnapshotRehearsal, InterruptedOps, and non-isolated QuietUninstall.

.PARAMETER ForcePhysicalHost
Required explicit override to run mutating modes on a non-VM physical machine.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet("SnapshotRehearsal", "InterruptedOps", "Endurance", "QuietUninstall")]
    [string]$Mode,

    [string]$OutputDir = "",

    [ValidateSet("Manual", "HyperV", "VirtualBox", "VMware")]
    [string]$Hypervisor = "Manual",

    [string]$VmName = "<VM_NAME>",
    [string]$SnapshotName = "wingovernor-clean",
    [string]$DiagnosticsExe = "",

    [ValidateRange(0, 10080)]
    [double]$DurationMinutes = 15,

    [ValidateRange(1, 3600)]
    [int]$SampleIntervalSeconds = 60,

    [string]$TargetExe = "",

    [ValidateRange(1, 300)]
    [int]$UninstallTimeoutSeconds = 30,

    [string]$OriginalsRegistryPath = "HKLM:\SOFTWARE\WinGovernor\Originals",
    [string]$RetiredOriginalsKeyName = "RetiredLegacyTweak_Rehearsal",
    [int[]]$ExpectedExitCodes = @(0),
    [switch]$IsolatedFixture,

    [switch]$AllowSystemMutation,
    [switch]$ForcePhysicalHost
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$snapshotScript = Join-Path $PSScriptRoot "Invoke-WinGovernorSnapshot.ps1"
if (-not (Test-Path -LiteralPath $snapshotScript)) {
    throw "Missing snapshot collector script: $snapshotScript"
}

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $stamp = (Get-Date).ToUniversalTime().ToString("yyyyMMdd-HHmmss")
    $OutputDir = Join-Path ([Environment]::GetFolderPath("LocalApplicationData")) ("WinGovernor\validation-runs\" + $stamp)
}
if (-not (Test-Path -LiteralPath $OutputDir)) {
    New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
}

function Invoke-SnapshotCapture {
    param(
        [string]$Label,
        [string]$FileName
    )
    $dest = Join-Path $OutputDir $FileName
    $invokeParams = @{
        OutputPath = $dest
        Label      = $Label
    }
    if (-not [string]::IsNullOrWhiteSpace($DiagnosticsExe)) {
        $invokeParams["DiagnosticsExe"] = $DiagnosticsExe
    }
    & $snapshotScript @invokeParams | Out-Null
    return (Get-Content -LiteralPath $dest -Raw -Encoding UTF8 | ConvertFrom-Json)
}

function Assert-MutationGuardrails {
    param([object]$InitialSnapshot)

    if (-not $AllowSystemMutation) {
        throw "Mode '$Mode' modifies system state. Re-run with -AllowSystemMutation inside a disposable VM."
    }

    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw "Mode '$Mode' requires an elevated PowerShell session (Run as administrator)."
    }

    if (-not [bool]$InitialSnapshot.host.isVm -and -not $ForcePhysicalHost) {
        throw "Refusing to run '$Mode' on a physical host ($($InitialSnapshot.host.vmVendor)). Run in a disposable VM or pass -ForcePhysicalHost explicitly."
    }
}

function Get-RestoreInstruction {
    switch ($Hypervisor) {
        "HyperV" { return "Restore-VMSnapshot -VMName `"$VmName`" -Name `"$SnapshotName`" -Confirm:`$false" }
        "VirtualBox" { return "VBoxManage snapshot `"$VmName`" restore `"$SnapshotName`"" }
        "VMware" { return "vmrun revertToSnapshot `"$VmName`" `"$SnapshotName`"" }
        default { return "Restore snapshot '$SnapshotName' in your hypervisor UI before running the post-restore check." }
    }
}

if ($Mode -eq "SnapshotRehearsal") {
    $baseline = Invoke-SnapshotCapture -Label "baseline" -FileName "01-baseline.json"
    Assert-MutationGuardrails -InitialSnapshot $baseline

    $canaryValue = "WinGovernor-Canary-" + (Get-Date).ToUniversalTime().ToString("yyyyMMddTHHmmssZ")
    $regPath = "HKLM:\SOFTWARE\WinGovernor"
    if (-not (Test-Path -LiteralPath $regPath)) {
        New-Item -Path $regPath -Force | Out-Null
    }
    New-ItemProperty -Path $regPath -Name "ValidationCanary" -Value $canaryValue -PropertyType String -Force | Out-Null

    $null = Invoke-SnapshotCapture -Label "mutated" -FileName "02-mutated.json"
    $baseFile = Join-Path $OutputDir "01-baseline.json"
    $mutFile = Join-Path $OutputDir "02-mutated.json"
    $restoredFile = Join-Path $OutputDir "03-post-restore.json"

    Write-Host ""
    Write-Host "=== Snapshot Rehearsal Ready ===" -ForegroundColor Cyan
    Write-Host "Baseline captured : $baseFile"
    Write-Host "Mutated captured  : $mutFile (ValidationCanary=$canaryValue)"
    Write-Host "IMPORTANT: Ensure OutputDir is stored outside the VM snapshot (host share) before restoring." -ForegroundColor Yellow
    Write-Host ""
    Write-Host "1. Restore your clean VM snapshot ($Hypervisor):"
    Write-Host "   $(Get-RestoreInstruction)"
    Write-Host "2. Inside the restored VM, capture post-restore state:"
    Write-Host "   powershell -ExecutionPolicy Bypass -File `"$snapshotScript`" -Label post-restore -OutputPath `"$restoredFile`""
    Write-Host "3. Verify baseline parity and canary removal:"
    Write-Host "   python scripts\validation\recovery_kit.py rehearse-snapshot --baseline `"$baseFile`" --mutated `"$mutFile`" --restored `"$restoredFile`""
    exit 0
}

if ($Mode -eq "InterruptedOps") {
    $before = Invoke-SnapshotCapture -Label "before-interruption" -FileName "01-before.json"
    Assert-MutationGuardrails -InitialSnapshot $before

    $programFiles = [Environment]::GetFolderPath("ProgramFiles")
    $installDir = Join-Path $programFiles "WinGovernor"
    $stalePath = Join-Path $installDir "WinGovernor-rehearsal.bak"
    $beforeFile = Join-Path $OutputDir "01-before.json"
    $afterFile = Join-Path $OutputDir "02-after-recovery.json"
    $rebootFile = Join-Path $OutputDir "03-after-reboot.json"

    if (Test-Path -LiteralPath $installDir) {
        Set-Content -LiteralPath $stalePath -Value "rehearsal-stale-marker" -Encoding Ascii
        $null = Invoke-SnapshotCapture -Label "stale-staged" -FileName "01b-stale-staged.json"
        Write-Host "Staged temporary marker: $stalePath" -ForegroundColor Yellow
    }
    else {
        Write-Host "WinGovernor is not installed at $installDir; skipping stale .bak marker write." -ForegroundColor Yellow
    }

    Write-Host ""
    Write-Host "=== Interrupted Operations Checklist ===" -ForegroundColor Cyan
    Write-Host "Before snapshot : $beforeFile"
    Write-Host "1. Interrupted update staging: launch WinGovernor.exe from Program Files so App.StopStaleInstancesAndCleanBak() cleans .bak markers."
    Write-Host "2. Interrupted boost: activate a boost profile, run 'Stop-Process -Name WinGovernor -Force', relaunch WinGovernor, and verify PausedServices restore."
    Write-Host "3. Interrupted tweak/uninstall: exercise partial tweak revert / uninstall cancellation and confirm HKLM:\SOFTWARE\WinGovernor\Originals stays retryable until restored."
    Write-Host "4. Capture post-recovery snapshot:"
    Write-Host "   powershell -ExecutionPolicy Bypass -File `"$snapshotScript`" -Label post-recovery -OutputPath `"$afterFile`""
    Write-Host "5. Reboot the VM, capture post-reboot snapshot:"
    Write-Host "   powershell -ExecutionPolicy Bypass -File `"$snapshotScript`" -Label post-reboot -OutputPath `"$rebootFile`""
    Write-Host "6. Verify recovery and reboot parity:"
    Write-Host "   python scripts\validation\recovery_kit.py diff --scenario interrupted-boost --before `"$beforeFile`" --after `"$afterFile`" --after-reboot `"$rebootFile`""
    exit 0
}

if ($Mode -eq "Endurance") {
    $totalSeconds = [int][Math]::Round($DurationMinutes * 60)
    $sampleCount = if ($totalSeconds -le 0) { 2 } else { [Math]::Max(2, [int][Math]::Floor($totalSeconds / $SampleIntervalSeconds) + 1) }
    Write-Host "Starting endurance run: $sampleCount checkpoints in $OutputDir (interval=${SampleIntervalSeconds}s)" -ForegroundColor Cyan

    $checkpointFiles = @()
    for ($i = 1; $i -le $sampleCount; $i++) {
        $fileName = ("checkpoint-{0:D3}.json" -f $i)
        $checkpointFiles += Join-Path $OutputDir $fileName
        $snap = Invoke-SnapshotCapture -Label ("checkpoint-" + $i) -FileName $fileName
        Write-Host ("[{0}/{1}] Captured {2} (crashLines={3}, hangLines={4}, paused={5})" -f `
            $i, $sampleCount, $fileName, $snap.runtime.crashLogLines, $snap.runtime.hangLogLines, @($snap.registry.winGovernorHklm.pausedServices).Count)
        if ($i -lt $sampleCount -and $totalSeconds -gt 0) {
            Start-Sleep -Seconds $SampleIntervalSeconds
        }
    }

    # Run it, not just find it: the Microsoft Store "python.exe" stub exists but cannot run anything.
    $hasPython = $false
    try {
        $null = & python -c "import sys" 2>&1
        $hasPython = $LASTEXITCODE -eq 0
    }
    catch { }
    if ($hasPython) {
        $kitScript = Join-Path $PSScriptRoot "recovery_kit.py"
        if (Test-Path -LiteralPath $kitScript) {
            & python $kitScript endurance-check --checkpoints $checkpointFiles
            exit $LASTEXITCODE
        }
    }

    Write-Host "Run endurance verification with:"
    Write-Host "  python scripts\validation\recovery_kit.py endurance-check --checkpoints `"$OutputDir`""
    exit 0
}

if ($Mode -eq "QuietUninstall") {
    $programFiles = [Environment]::GetFolderPath("ProgramFiles")
    $programFilesX86 = [Environment]::GetFolderPath("ProgramFilesX86")
    $beforeFile = Join-Path $OutputDir "01-before.json"
    $afterFile = Join-Path $OutputDir "02-after-quiet-uninstall.json"
    $resultFile = Join-Path $OutputDir "quiet-uninstall-result.json"

    if ($IsolatedFixture) {
        if ([string]::IsNullOrWhiteSpace($TargetExe) -or -not (Test-Path -LiteralPath $TargetExe)) {
            throw "QuietUninstall -IsolatedFixture requires an existing -TargetExe path."
        }
        $resolvedTarget = [System.IO.Path]::GetFullPath($TargetExe)
        foreach ($protectedRoot in @($programFiles, $programFilesX86)) {
            if (-not [string]::IsNullOrWhiteSpace($protectedRoot) -and
                $resolvedTarget.StartsWith($protectedRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
                throw "Refusing to run -IsolatedFixture against a protected Program Files target."
            }
        }
        if ($OriginalsRegistryPath -notmatch '^HKCU:\\Software\\WinGovernor_Test_[A-Za-z0-9_-]+\\Originals$') {
            throw "QuietUninstall -IsolatedFixture requires -OriginalsRegistryPath under HKCU:\Software\WinGovernor_Test_<id>\Originals."
        }
    }
    else {
        $before = Invoke-SnapshotCapture -Label "before-quiet-uninstall" -FileName "01-before.json"
        Assert-MutationGuardrails -InitialSnapshot $before
        if ([string]::IsNullOrWhiteSpace($TargetExe)) {
            $TargetExe = Join-Path (Join-Path $programFiles "WinGovernor") "WinGovernor.exe"
        }
        if (-not (Test-Path -LiteralPath $TargetExe)) {
            throw "Target executable not found for QuietUninstall rehearsal: $TargetExe"
        }
    }

    $sentinelValue = '{"retired":true,"source":"quiet-uninstall-rehearsal"}'
    if (-not (Test-Path -LiteralPath $OriginalsRegistryPath)) {
        New-Item -Path $OriginalsRegistryPath -Force | Out-Null
    }
    New-ItemProperty -Path $OriginalsRegistryPath -Name $RetiredOriginalsKeyName -Value $sentinelValue -PropertyType String -Force | Out-Null

    if (-not $IsolatedFixture) {
        $null = Invoke-SnapshotCapture -Label "retired-originals-seeded" -FileName "01b-retired-seeded.json"
    }

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $ext = [System.IO.Path]::GetExtension($TargetExe)
    if ($IsolatedFixture -and ($ext -ieq ".cmd" -or $ext -ieq ".bat")) {
        $psi.FileName = Join-Path ([Environment]::SystemDirectory) "cmd.exe"
        $psi.Arguments = "/d /c `"`"$TargetExe`" --uninstall --quiet`""
    }
    else {
        $psi.FileName = $TargetExe
        $psi.Arguments = "--uninstall --quiet"
    }
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true

    $proc = [System.Diagnostics.Process]::Start($psi)
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $modalDetected = $false
    while (-not $proc.HasExited -and $sw.ElapsedMilliseconds -lt ($UninstallTimeoutSeconds * 1000)) {
        try {
            $proc.Refresh()
            if ($proc.MainWindowHandle -ne [IntPtr]::Zero) {
                $modalDetected = $true
            }
        }
        catch { }
        Start-Sleep -Milliseconds 100
    }
    $sw.Stop()

    $exited = [bool]$proc.HasExited
    $timedOut = -not $exited
    $exitCode = $null
    if ($exited) {
        $exitCode = [int]$proc.ExitCode
    }
    else {
        $modalDetected = $true
        try {
            & (Join-Path ([Environment]::SystemDirectory) "taskkill.exe") /PID $proc.Id /T /F 2>$null | Out-Null
        }
        catch { }
        try {
            if (-not $proc.HasExited) {
                $proc.Kill()
            }
            $null = $proc.WaitForExit(2000)
        }
        catch { }
    }
    $proc.Dispose()

    $retiredPreserved = $false
    if (Test-Path -LiteralPath $OriginalsRegistryPath) {
        try {
            $item = Get-ItemProperty -LiteralPath $OriginalsRegistryPath -Name $RetiredOriginalsKeyName -ErrorAction Stop
            $actualVal = $item.$RetiredOriginalsKeyName
            $retiredPreserved = ([string]$actualVal -ceq $sentinelValue)
        }
        catch {
            $retiredPreserved = $false
        }
    }

    $failures = @()
    if ($timedOut) {
        $failures += "Process did not exit within ${UninstallTimeoutSeconds}s (possible modal dialog or hang)."
    }
    if ($modalDetected -and -not $timedOut) {
        $failures += "Visible window or modal dialog handle detected during --uninstall --quiet."
    }
    if ($exited -and ($ExpectedExitCodes -notcontains $exitCode)) {
        $failures += "Unexpected exit code $exitCode (expected: $($ExpectedExitCodes -join ', '))."
    }
    if (-not $retiredPreserved) {
        $failures += "Retired Originals key '$RetiredOriginalsKeyName' was removed or modified."
    }

    $result = [ordered]@{
        mode                      = "QuietUninstall"
        isolatedFixture           = [bool]$IsolatedFixture
        arguments                 = "--uninstall --quiet"
        exited                    = $exited
        timedOut                  = $timedOut
        exitCode                  = $exitCode
        expectedExitCodes         = @($ExpectedExitCodes)
        modalDialogDetected       = $modalDetected
        retiredOriginalsKey       = $RetiredOriginalsKeyName
        retiredOriginalsPreserved = $retiredPreserved
        status                    = if (@($failures).Count -eq 0) { "pass" } else { "fail" }
        failures                  = @($failures)
    }

    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    $resultJson = ($result | ConvertTo-Json -Depth 6) + [Environment]::NewLine
    [System.IO.File]::WriteAllText($resultFile, $resultJson, $utf8NoBom)

    if (-not $IsolatedFixture) {
        $null = Invoke-SnapshotCapture -Label "after-quiet-uninstall" -FileName "02-after-quiet-uninstall.json"
        Write-Host ""
        Write-Host "=== Quiet Uninstall Rehearsal Complete ===" -ForegroundColor Cyan
        Write-Host "Result JSON : $resultFile"
        Write-Host "Verify quiet-uninstall diff (preserving retired Originals and HKCU preferences) with:"
        Write-Host "  python scripts\validation\recovery_kit.py diff --scenario none --before `"$beforeFile`" --after `"$afterFile`" --allow-path install.exeExists --allow-path install.fileVersion --allow-path install.sha256 --allow-path install.aclProtected --allow-path install.uninstallEntry --allow-path install.shortcuts --allow-path install.scheduledTasks.WinGovernor_Autostart"
    }

    if ($result.status -ne "pass") {
        foreach ($msg in $failures) {
            Write-Host "[FAIL] $msg" -ForegroundColor Red
        }
        exit 1
    }
    Write-Host "[PASS] QuietUninstall rehearsal passed (exitCode=$exitCode, retiredOriginalsPreserved=$retiredPreserved)." -ForegroundColor Green
    exit 0
}
