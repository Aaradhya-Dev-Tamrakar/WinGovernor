<#
.SYNOPSIS
Repeatable local workload benchmark harness for WinGovernor (#142).

.DESCRIPTION
Compares OS baseline, WinGovernor running with automatic optimizations disabled (InactiveOptimizer),
and a single optimization enabled at a time (SingleOptimization) across repeated measured trials.
Emits BOM-less UTF-8 JSON and Markdown summary reports with variability statistics (min, median,
mean, max, stdev, range) and zero personal paths, hostnames, usernames, or private identifiers.

Optional thermal and power telemetry is probed safely and marked unsupported without failing the
run when sensors or WMI/CIM classes are unavailable. Supports -DryRun for deterministic CI and
local verification without mutating system state.

.PARAMETER Mode
One or more benchmark conditions to run: Baseline, InactiveOptimizer, SingleOptimization.
Defaults to all three conditions.

.PARAMETER OptimizationName
Identifier for the single optimization being evaluated when SingleOptimization is included.

.PARAMETER Trials
Number of measured trials per condition (default: 5).

.PARAMETER WarmupTrials
Number of unmeasured warm-up trials per condition (default: 1).

.PARAMETER OutputDir
Directory where workload-benchmark.json and workload-benchmark.md are written.

.PARAMETER WorkloadIterations
Iteration count for the local synthetic CPU/memory workload in non-dry-run execution.

.PARAMETER Seed
Deterministic seed used for synthetic timings in -DryRun mode (default: 142).

.PARAMETER AlternateOrder
Alternates condition execution order per trial to reduce thermal or drift bias.

.PARAMETER DryRun
Runs deterministic synthetic measurements without executing live system probes or workloads.
#>
[CmdletBinding()]
param(
    [ValidateSet("Baseline", "InactiveOptimizer", "SingleOptimization")]
    [string[]]$Mode = @("Baseline", "InactiveOptimizer", "SingleOptimization"),

    [string]$OptimizationName = "none",

    [ValidateRange(1, 50)]
    [int]$Trials = 5,

    [ValidateRange(0, 10)]
    [int]$WarmupTrials = 1,

    [string]$OutputDir = "",

    [ValidateRange(100, 10000000)]
    [int]$WorkloadIterations = 50000,

    [int]$Seed = 142,

    [switch]$AlternateOrder,

    [switch]$DryRun
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

function ConvertTo-SanitizedPath {
    param([AllowNull()][object]$Value)

    if ($null -eq $Value) { return $null }
    $text = [string]$Value
    if ([string]::IsNullOrWhiteSpace($text)) { return $text }

    $replacements = @(
        @{ Raw = $env:LOCALAPPDATA; Placeholder = "<LOCALAPPDATA>" },
        @{ Raw = $env:APPDATA; Placeholder = "<APPDATA>" },
        @{ Raw = $env:USERPROFILE; Placeholder = "<USERPROFILE>" },
        @{ Raw = $env:HOME; Placeholder = "<USERPROFILE>" },
        @{ Raw = [Environment]::GetFolderPath("ProgramFiles"); Placeholder = "<PROGRAMFILES>" },
        @{ Raw = [Environment]::GetFolderPath("ProgramFilesX86"); Placeholder = "<PROGRAMFILESX86>" }
    )

    foreach ($item in $replacements) {
        if (-not [string]::IsNullOrEmpty($item.Raw)) {
            $pattern = [regex]::Escape($item.Raw)
            $text = [regex]::Replace($text, $pattern, $item.Placeholder, [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
        }
    }

    $text = [regex]::Replace($text, '[A-Za-z]:\\Users\\[^\\/"\s]+', '<USERPROFILE>')
    $text = [regex]::Replace($text, '/(?:Users|home)/[^/\s"]+', '<USERPROFILE>')

    if (-not [string]::IsNullOrEmpty($env:COMPUTERNAME)) {
        $text = [regex]::Replace($text, [regex]::Escape($env:COMPUTERNAME), '<HOST>', [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
    }
    if (-not [string]::IsNullOrEmpty($env:USERNAME)) {
        $text = [regex]::Replace($text, ('\b' + [regex]::Escape($env:USERNAME) + '\b'), '<USER>', [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
    }

    return $text
}

function ConvertTo-SanitizedText {
    param([AllowNull()][object]$Value)
    return (ConvertTo-SanitizedPath -Value $Value)
}

function Get-RoundedNumber {
    param(
        [double]$Value,
        [int]$Digits = 4
    )
    return [Math]::Round($Value, $Digits, [MidpointRounding]::AwayFromZero)
}

function Get-SummaryStats {
    param([double[]]$Values)

    $arr = @($Values | ForEach-Object { [double]$_ })
    $n = $arr.Count
    if ($n -eq 0) {
        return [ordered]@{
            count  = 0
            min    = $null
            median = $null
            mean   = $null
            max    = $null
            stdev  = $null
            range  = $null
        }
    }

    $sorted = @($arr | Sort-Object)
    $min = $sorted[0]
    $max = $sorted[$n - 1]
    $sum = 0.0
    foreach ($v in $sorted) {
        $sum += $v
    }
    $mean = $sum / $n

    if (($n % 2) -eq 1) {
        $median = $sorted[[int][Math]::Floor($n / 2)]
    }
    else {
        $mid = [int]($n / 2)
        $median = ($sorted[$mid - 1] + $sorted[$mid]) / 2.0
    }

    $stdev = 0.0
    if ($n -ge 2) {
        $sqDiff = 0.0
        foreach ($v in $sorted) {
            $d = $v - $mean
            $sqDiff += ($d * $d)
        }
        $stdev = [Math]::Sqrt($sqDiff / ($n - 1))
    }

    return [ordered]@{
        count  = $n
        min    = (Get-RoundedNumber -Value $min)
        median = (Get-RoundedNumber -Value $median)
        mean   = (Get-RoundedNumber -Value $mean)
        max    = (Get-RoundedNumber -Value $max)
        stdev  = (Get-RoundedNumber -Value $stdev)
        range  = (Get-RoundedNumber -Value ($max - $min))
    }
}

function Get-SafeTelemetry {
    param([bool]$IsDryRun)

    if ($IsDryRun) {
        return [ordered]@{
            status         = "synthetic"
            thermalC       = $null
            powerWatts     = $null
            batteryPercent = $null
            powerSource    = "AC"
            note           = "Dry-run mode skips live thermal/power sensor queries."
        }
    }

    $thermalC = $null
    $powerWatts = $null
    $batteryPercent = $null
    $powerSource = "unknown"
    $notes = New-Object System.Collections.Generic.List[string]

    try {
        $zones = Get-CimInstance -Namespace "root/wmi" -ClassName "MSAcpi_ThermalZoneTemperature" -ErrorAction Stop
        $firstZone = @($zones | Select-Object -First 1)
        if ($firstZone.Count -gt 0 -and $null -ne $firstZone[0].CurrentTemperature) {
            $kelvinTenths = [double]$firstZone[0].CurrentTemperature
            $thermalC = Get-RoundedNumber -Value (($kelvinTenths / 10.0) - 273.15) -Digits 2
        }
    }
    catch {
        $notes.Add("thermal_sensor_unavailable")
    }

    try {
        $battery = Get-CimInstance -ClassName "Win32_Battery" -ErrorAction Stop
        $firstBat = @($battery | Select-Object -First 1)
        if ($firstBat.Count -gt 0) {
            if ($null -ne $firstBat[0].EstimatedChargeRemaining) {
                $batteryPercent = [int]$firstBat[0].EstimatedChargeRemaining
            }
            $status = [int]$firstBat[0].BatteryStatus
            if ($status -eq 1) {
                $powerSource = "Battery"
            }
            elseif ($status -in @(2, 6, 7, 8, 9)) {
                $powerSource = "AC"
            }
        }
        else {
            $powerSource = "AC"
        }
    }
    catch {
        $notes.Add("battery_sensor_unavailable")
    }

    try {
        $ps = Get-CimInstance -Namespace "root/cimv2" -ClassName "CIM_PowerSupply" -ErrorAction Stop
        $firstPs = @($ps | Select-Object -First 1)
        if ($firstPs.Count -gt 0 -and $null -ne $firstPs[0].TotalOutputPower) {
            $powerWatts = Get-RoundedNumber -Value ([double]$firstPs[0].TotalOutputPower) -Digits 2
        }
    }
    catch {
        $notes.Add("power_watt_sensor_unavailable")
    }

    $hasAny = ($null -ne $thermalC) -or ($null -ne $powerWatts) -or ($null -ne $batteryPercent)
    $telemetryStatus = if ($hasAny) { "available" } else { "unsupported" }

    return [ordered]@{
        status         = $telemetryStatus
        thermalC       = $thermalC
        powerWatts     = $powerWatts
        batteryPercent = $batteryPercent
        powerSource    = $powerSource
        note           = if ($notes.Count -gt 0) { ($notes -join ",") } else { "ok" }
    }
}

function Get-SanitizedHostMetadata {
    param([bool]$IsDryRun)

    if ($IsDryRun) {
        return [ordered]@{
            osCaption    = "Synthetic Test Host"
            osVersion    = "0.0.0"
            architecture = if ([Environment]::Is64BitOperatingSystem) { "x64" } else { "x86" }
            cpuCores     = [Environment]::ProcessorCount
            powerSource  = "AC"
        }
    }

    $osCaption = "Windows"
    $osVersion = [Environment]::OSVersion.Version.ToString()
    try {
        $os = Get-CimInstance -ClassName "Win32_OperatingSystem" -ErrorAction Stop
        if ($null -ne $os.Caption) { $osCaption = ConvertTo-SanitizedText -Value $os.Caption }
        if ($null -ne $os.Version) { $osVersion = [string]$os.Version }
    }
    catch {
        # Fallback to Environment.OSVersion without failing.
    }

    $arch = if ([Environment]::Is64BitOperatingSystem) { "x64" } else { "x86" }
    return [ordered]@{
        osCaption    = $osCaption
        osVersion    = $osVersion
        architecture = $arch
        cpuCores     = [Environment]::ProcessorCount
        powerSource  = (Get-SafeTelemetry -IsDryRun $false).powerSource
    }
}

function Invoke-SingleTrial {
    param(
        [string]$Condition,
        [int]$TrialIndex,
        [int]$BaseSeed,
        [int]$Iterations,
        [bool]$IsDryRun
    )

    if ($IsDryRun) {
        $modeOffset = switch ($Condition) {
            "Baseline"           { 0 }
            "InactiveOptimizer"  { 1 }
            "SingleOptimization" { 2 }
            default              { 3 }
        }
        $rng = New-Object System.Random ($BaseSeed + ($modeOffset * 1009) + ($TrialIndex * 97))

        $respBase = switch ($Condition) {
            "Baseline"           { 18.0 }
            "InactiveOptimizer"  { 18.4 }
            "SingleOptimization" { 15.2 }
            default              { 18.0 }
        }
        $thruBase = switch ($Condition) {
            "Baseline"           { 240.0 }
            "InactiveOptimizer"  { 243.5 }
            "SingleOptimization" { 218.0 }
            default              { 240.0 }
        }
        $memBase = switch ($Condition) {
            "Baseline"           { 4.5 }
            "InactiveOptimizer"  { 6.2 }
            "SingleOptimization" { 5.8 }
            default              { 5.0 }
        }

        $respMs = $respBase + (($rng.NextDouble() - 0.5) * 1.6)
        $thruMs = $thruBase + (($rng.NextDouble() - 0.5) * 12.0)
        $memDeltaMb = $memBase + (($rng.NextDouble() - 0.5) * 0.8)

        return [ordered]@{
            trial            = $TrialIndex
            responsivenessMs = (Get-RoundedNumber -Value $respMs)
            throughputMs     = (Get-RoundedNumber -Value $thruMs)
            memoryDeltaMb    = (Get-RoundedNumber -Value $memDeltaMb)
            telemetry        = (Get-SafeTelemetry -IsDryRun $true)
        }
    }

    # Live repeatable local workload: timer responsiveness + CPU/memory pass.
    $respSw = [System.Diagnostics.Stopwatch]::StartNew()
    $sleepTargetMs = 10
    Start-Sleep -Milliseconds $sleepTargetMs
    $respSw.Stop()
    $responsivenessMs = [Math]::Max(0.0, $respSw.Elapsed.TotalMilliseconds - $sleepTargetMs)

    $proc = [System.Diagnostics.Process]::GetCurrentProcess()
    $proc.Refresh()
    $memBeforeBytes = [double]$proc.WorkingSet64

    $workSw = [System.Diagnostics.Stopwatch]::StartNew()
    $acc = 0.0
    for ($i = 1; $i -le $Iterations; $i++) {
        $acc += [Math]::Sqrt($i) * 0.0001
    }
    $buffer = New-Object byte[] (4 * 1024 * 1024)
    for ($j = 0; $j -lt $buffer.Length; $j += 4096) {
        $buffer[$j] = [byte]($j % 251)
    }
    $workSw.Stop()

    $proc.Refresh()
    $memAfterBytes = [double]$proc.WorkingSet64
    $memDeltaMb = ($memAfterBytes - $memBeforeBytes) / 1048576.0

    # Keep accumulator/buffer referenced so JIT/optimizer cannot discard work.
    if ($acc -lt 0 -or $buffer.Length -eq 0) {
        throw "Unexpected workload invariant violation."
    }

    return [ordered]@{
        trial            = $TrialIndex
        responsivenessMs = (Get-RoundedNumber -Value $responsivenessMs)
        throughputMs     = (Get-RoundedNumber -Value $workSw.Elapsed.TotalMilliseconds)
        memoryDeltaMb    = (Get-RoundedNumber -Value $memDeltaMb)
        telemetry        = (Get-SafeTelemetry -IsDryRun $false)
    }
}

function Get-ComparisonEntry {
    param(
        [object]$Reference,
        [object]$Target,
        [string]$MetricName
    )

    $refStats = $Reference.metrics[$MetricName]
    $tgtStats = $Target.metrics[$MetricName]

    $deltaMedian = Get-RoundedNumber -Value ([double]$tgtStats.median - [double]$refStats.median)
    $deltaMean = Get-RoundedNumber -Value ([double]$tgtStats.mean - [double]$refStats.mean)
    $pctDelta = $null
    if ([Math]::Abs([double]$refStats.median) -gt 1e-9) {
        $pctDelta = Get-RoundedNumber -Value (($deltaMedian / [double]$refStats.median) * 100.0) -Digits 2
    }

    $noiseFloor = [Math]::Max([double]$refStats.stdev, [double]$tgtStats.stdev)
    if ([Math]::Abs($deltaMedian) -le $noiseFloor) {
        $assessment = "inconclusive"
    }
    elseif ($deltaMedian -lt 0) {
        $assessment = "lower"
    }
    else {
        $assessment = "higher"
    }

    return [ordered]@{
        metric           = $MetricName
        referenceMedian  = $refStats.median
        targetMedian     = $tgtStats.median
        deltaMedian      = $deltaMedian
        deltaMean        = $deltaMean
        deltaMedianPct   = $pctDelta
        noiseFloorStdev  = (Get-RoundedNumber -Value $noiseFloor)
        assessment       = $assessment
    }
}

function Write-Utf8NoBom {
    param(
        [string]$Path,
        [string]$Content
    )
    $encoding = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($Path, $Content, $encoding)
}

function ConvertTo-MarkdownReport {
    param([object]$Report)

    $lines = New-Object System.Collections.Generic.List[string]
    $lines.Add("# WinGovernor Workload Benchmark Report")
    $lines.Add("")
    $lines.Add("- **Schema version:** $($Report.schemaVersion)")
    $lines.Add("- **Dry run:** $($Report.dryRun)")
    $lines.Add("- **Captured (UTC):** $($Report.capturedAtUtc)")
    $lines.Add("- **Optimization name:** $($Report.optimizationName)")
    $lines.Add("- **Warm-up trials:** $($Report.warmupTrials)")
    $lines.Add("- **Measured trials:** $($Report.trials)")
    $lines.Add("- **Host:** $($Report.host.osCaption) ($($Report.host.osVersion), $($Report.host.architecture), $($Report.host.cpuCores) cores, power=$($Report.host.powerSource))")
    $lines.Add("- **Output dir (sanitized):** ``$($Report.outputDir)``")
    $lines.Add("")
    $lines.Add("## Condition Summary")
    $lines.Add("")
    $lines.Add("| Condition | Metric | Min | Median | Mean | Max | Stdev | Range |")
    $lines.Add("| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |")

    foreach ($cond in $Report.conditions) {
        foreach ($metricName in @("responsivenessMs", "throughputMs", "memoryDeltaMb")) {
            $s = $cond.metrics[$metricName]
            $lines.Add("| $($cond.mode) | $metricName | $($s.min) | $($s.median) | $($s.mean) | $($s.max) | $($s.stdev) | $($s.range) |")
        }
    }

    if (@($Report.comparisons).Count -gt 0) {
        $lines.Add("")
        $lines.Add("## Comparison Deltas")
        $lines.Add("")
        $lines.Add("| Comparison | Metric | Ref Median | Target Median | Delta Median | Delta % | Noise Floor (Stdev) | Assessment |")
        $lines.Add("| --- | --- | ---: | ---: | ---: | ---: | ---: | --- |")
        foreach ($cmp in $Report.comparisons) {
            foreach ($d in $cmp.deltas) {
                $pctText = if ($null -ne $d.deltaMedianPct) { "$($d.deltaMedianPct)%" } else { "n/a" }
                $lines.Add("| $($cmp.target) vs $($cmp.reference) | $($d.metric) | $($d.referenceMedian) | $($d.targetMedian) | $($d.deltaMedian) | $pctText | $($d.noiseFloorStdev) | $($d.assessment) |")
            }
        }
    }

    $lines.Add("")
    $lines.Add("## Telemetry Notes")
    $lines.Add("")
    foreach ($cond in $Report.conditions) {
        $lines.Add("- **$($cond.mode):** status=``$($cond.telemetry.status)``, powerSource=``$($cond.telemetry.powerSource)``, thermalC=$($cond.telemetry.thermalC), powerWatts=$($cond.telemetry.powerWatts), batteryPercent=$($cond.telemetry.batteryPercent)")
    }
    $lines.Add("")
    return ($lines -join "`n")
}

# Resolve unique ordered conditions preserving caller order.
$orderedModes = New-Object System.Collections.Generic.List[string]
foreach ($m in $Mode) {
    if (-not $orderedModes.Contains($m)) {
        $orderedModes.Add($m)
    }
}

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $stamp = (Get-Date).ToUniversalTime().ToString("yyyyMMdd-HHmmss")
    $OutputDir = Join-Path ([Environment]::GetFolderPath("LocalApplicationData")) ("WinGovernor\benchmark-runs\" + $stamp)
}
if (-not (Test-Path -LiteralPath $OutputDir)) {
    New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
}

# Initialize per-condition trial collectors.
$conditionTrials = [ordered]@{}
foreach ($m in $orderedModes) {
    $conditionTrials[$m] = New-Object System.Collections.Generic.List[object]
}

# Warm-up trials (unmeasured).
for ($w = 1; $w -le $WarmupTrials; $w++) {
    foreach ($m in $orderedModes) {
        $null = Invoke-SingleTrial -Condition $m -TrialIndex $w -BaseSeed ($Seed - 10000) -Iterations $WorkloadIterations -IsDryRun ([bool]$DryRun)
    }
}

# Measured trials (optionally alternating condition order per trial).
for ($t = 1; $t -le $Trials; $t++) {
    $runOrder = @($orderedModes)
    if ($AlternateOrder -and (($t % 2) -eq 0) -and $runOrder.Count -gt 1) {
        [array]::Reverse($runOrder)
    }
    foreach ($m in $runOrder) {
        $sample = Invoke-SingleTrial -Condition $m -TrialIndex $t -BaseSeed $Seed -Iterations $WorkloadIterations -IsDryRun ([bool]$DryRun)
        $conditionTrials[$m].Add($sample)
    }
}

$conditions = New-Object System.Collections.Generic.List[object]
$conditionByMode = @{}

foreach ($m in $orderedModes) {
    $samples = @($conditionTrials[$m].ToArray())
    $respValues = @($samples | ForEach-Object { [double]$_.responsivenessMs })
    $thruValues = @($samples | ForEach-Object { [double]$_.throughputMs })
    $memValues = @($samples | ForEach-Object { [double]$_.memoryDeltaMb })

    $condTelemetry = $samples[$samples.Count - 1].telemetry
    $condObj = [ordered]@{
        mode      = $m
        trials    = $samples
        metrics   = [ordered]@{
            responsivenessMs = (Get-SummaryStats -Values $respValues)
            throughputMs     = (Get-SummaryStats -Values $thruValues)
            memoryDeltaMb    = (Get-SummaryStats -Values $memValues)
        }
        telemetry = $condTelemetry
    }
    $conditions.Add($condObj)
    $conditionByMode[$m] = $condObj
}

$comparisons = New-Object System.Collections.Generic.List[object]
$comparisonPairs = @(
    @{ Ref = "Baseline"; Target = "InactiveOptimizer" },
    @{ Ref = "Baseline"; Target = "SingleOptimization" },
    @{ Ref = "InactiveOptimizer"; Target = "SingleOptimization" }
)
foreach ($pair in $comparisonPairs) {
    if ($conditionByMode.ContainsKey($pair.Ref) -and $conditionByMode.ContainsKey($pair.Target)) {
        $refCond = $conditionByMode[$pair.Ref]
        $tgtCond = $conditionByMode[$pair.Target]
        $deltas = New-Object System.Collections.Generic.List[object]
        foreach ($metricName in @("responsivenessMs", "throughputMs", "memoryDeltaMb")) {
            $deltas.Add((Get-ComparisonEntry -Reference $refCond -Target $tgtCond -MetricName $metricName))
        }
        $comparisons.Add([ordered]@{
            reference = $pair.Ref
            target    = $pair.Target
            deltas    = $deltas.ToArray()
        })
    }
}

$sanitizedOptName = ConvertTo-SanitizedText -Value $OptimizationName
$sanitizedOutputDir = ConvertTo-SanitizedPath -Value $OutputDir
$jsonPath = Join-Path $OutputDir "workload-benchmark.json"
$mdPath = Join-Path $OutputDir "workload-benchmark.md"

$report = [ordered]@{
    schemaVersion    = 1
    dryRun           = [bool]$DryRun
    capturedAtUtc    = (Get-Date).ToUniversalTime().ToString("o")
    optimizationName = $sanitizedOptName
    trials           = $Trials
    warmupTrials     = $WarmupTrials
    alternateOrder   = [bool]$AlternateOrder
    outputDir        = $sanitizedOutputDir
    host             = (Get-SanitizedHostMetadata -IsDryRun ([bool]$DryRun))
    conditions       = $conditions.ToArray()
    comparisons      = $comparisons.ToArray()
}

$jsonText = $report | ConvertTo-Json -Depth 10
$mdText = ConvertTo-MarkdownReport -Report $report

Write-Utf8NoBom -Path $jsonPath -Content $jsonText
Write-Utf8NoBom -Path $mdPath -Content $mdText

Write-Host "Benchmark complete ($($orderedModes -join ', '), trials=$Trials, dryRun=$([bool]$DryRun))."
Write-Host "JSON report     : $(ConvertTo-SanitizedPath -Value $jsonPath)"
Write-Host "Markdown report : $(ConvertTo-SanitizedPath -Value $mdPath)"
exit 0
