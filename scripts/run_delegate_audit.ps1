param(
    [string]$AssemblyPath,
    [string]$MethodReportPath,
    [switch]$Hybrid,
    [switch]$SkipProtect,
    [int]$Top = 25
)

$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$protectorProject = Join-Path $repoRoot "ZenithVM.Protector\ZenithVM.Protector.csproj"

function Resolve-ManagedInputPath {
    param(
        [Parameter(Mandatory = $true)]
        [string]$InputPath
    )

    $fullPath = [System.IO.Path]::GetFullPath($InputPath)
    if (-not (Test-Path $fullPath)) {
        throw "Assembly not found: $fullPath"
    }

    if ([System.IO.Path]::GetExtension($fullPath) -ine ".exe") {
        return $fullPath
    }

    $sideBySideDll = [System.IO.Path]::ChangeExtension($fullPath, ".dll")
    if (Test-Path $sideBySideDll) {
        return $sideBySideDll
    }

    return $fullPath
}

function Get-OutcomeCount {
    param(
        $Items,
        [string]$Outcome
    )

    return @($Items | Where-Object { $_.outcome -eq $Outcome }).Count
}

function Test-IsDelegateHeavy {
    param(
        $MethodItem
    )

    $name = [string]$MethodItem.methodFullName
    $featureFlags = [string]$MethodItem.featureFlags
    $opcodes = @($MethodItem.notableOpcodes | ForEach-Object { [string]$_ })
    $delegateSignals = @($MethodItem.delegateSignals | ForEach-Object { [string]$_ })
    $notableCallTargets = @($MethodItem.notableCallTargets | ForEach-Object { [string]$_ })

    if ($opcodes -contains "Ldftn" -or $opcodes -contains "Ldvirtftn") {
        return $true
    }

    if ($delegateSignals.Count -gt 0 -or $featureFlags -match "has_delegate_patterns") {
        return $true
    }

    if (@($notableCallTargets | Where-Object {
                $_ -match "System\\.Delegate::(Combine|Remove|CreateDelegate)"
                -or $_ -match "System\\.Reflection\\.Method(Info|Base)::CreateDelegate"
            }).Count -gt 0) {
        return $true
    }

    if ($name -match "Delegate|Func|Action|MulticastDelegate|\<\>c|\<\>c__DisplayClass|\<.*\>") {
        return $true
    }

    if ($featureFlags -match "has_methodspec" -and $name -match "DisplayClass|Delegate") {
        return $true
    }

    return $false
}

function Invoke-ProtectionIfNeeded {
    param(
        [Parameter(Mandatory = $true)]
        [string]$TargetPath,
        [switch]$UseHybrid
    )

    $managedInputPath = Resolve-ManagedInputPath -InputPath $TargetPath
    $outputDir = Join-Path ([System.IO.Path]::GetDirectoryName($managedInputPath)) "zenith_done"
    $modeArg = if ($UseHybrid) { "--hybrid" } else { "--strict-vm" }

    Write-Host "[delegate-audit] Protecting target: $managedInputPath ($modeArg)"
    dotnet run --project $protectorProject -c Release -- $managedInputPath $modeArg | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "Protector failed with exit=$LASTEXITCODE"
    }

    return $outputDir
}

if ([string]::IsNullOrWhiteSpace($MethodReportPath)) {
    if ([string]::IsNullOrWhiteSpace($AssemblyPath)) {
        throw "Either -AssemblyPath or -MethodReportPath is required."
    }

    $managedInputPath = Resolve-ManagedInputPath -InputPath $AssemblyPath
    $outputDir = Join-Path ([System.IO.Path]::GetDirectoryName($managedInputPath)) "zenith_done"
    if (-not $SkipProtect -or -not (Test-Path (Join-Path $outputDir "zenith_method_report.json"))) {
        $outputDir = Invoke-ProtectionIfNeeded -TargetPath $AssemblyPath -UseHybrid:$Hybrid
    }

    $MethodReportPath = Join-Path $outputDir "zenith_method_report.json"
}

$resolvedMethodReport = [System.IO.Path]::GetFullPath($MethodReportPath)
if (-not (Test-Path $resolvedMethodReport)) {
    throw "Method report not found: $resolvedMethodReport"
}

$payload = Get-Content $resolvedMethodReport -Raw | ConvertFrom-Json
$methods = @($payload.methods)
$delegateMethods = @($methods | Where-Object { Test-IsDelegateHeavy -MethodItem $_ })

$strictCount = Get-OutcomeCount -Items $delegateMethods -Outcome "strict-virtualized"
$fallbackCount = Get-OutcomeCount -Items $delegateMethods -Outcome "fallback-wrapped"
$skippedCount = Get-OutcomeCount -Items $delegateMethods -Outcome "skipped"
$policyExcludedCount = Get-OutcomeCount -Items $delegateMethods -Outcome "policy-excluded"
$candidateCount = @($delegateMethods | Where-Object { $_.candidate }).Count

Write-Host "[delegate-audit] Method report: $resolvedMethodReport"
Write-Host "[delegate-audit] Delegate-heavy methods: total=$($delegateMethods.Count) candidate=$candidateCount strict=$strictCount fallback=$fallbackCount skipped=$skippedCount policyExcluded=$policyExcludedCount"

$opHistogram = @{}
$signalHistogram = @{}
foreach ($item in $delegateMethods) {
    foreach ($opcode in @($item.notableOpcodes)) {
        $name = [string]$opcode
        if ([string]::IsNullOrWhiteSpace($name)) {
            continue
        }

        if (-not $opHistogram.ContainsKey($name)) {
            $opHistogram[$name] = 0
        }

        $opHistogram[$name]++
    }

    foreach ($signal in @($item.delegateSignals)) {
        $signalName = [string]$signal
        if ([string]::IsNullOrWhiteSpace($signalName)) {
            continue
        }

        if (-not $signalHistogram.ContainsKey($signalName)) {
            $signalHistogram[$signalName] = 0
        }

        $signalHistogram[$signalName]++
    }
}

if ($opHistogram.Count -gt 0) {
    Write-Host "[delegate-audit] Notable opcode histogram:"
    foreach ($entry in $opHistogram.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First $Top) {
        Write-Host "  $($entry.Key): $($entry.Value)"
    }
}

if ($signalHistogram.Count -gt 0) {
    Write-Host "[delegate-audit] Delegate signal histogram:"
    foreach ($entry in $signalHistogram.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First $Top) {
        Write-Host "  $($entry.Key): $($entry.Value)"
    }
}

$blocking = @($delegateMethods | Where-Object { $_.candidate -and $_.outcome -ne "strict-virtualized" })
if ($blocking.Count -gt 0) {
    Write-Host "[delegate-audit] Non-strict delegate-heavy methods:"
    foreach ($item in $blocking | Select-Object -First $Top) {
        Write-Host "  $($item.methodFullName) -> $($item.outcome) -> $($item.firstBlockingReason)"
    }
}

$auditPayload = [ordered]@{
    generatedUtc = [DateTime]::UtcNow
    methodReportPath = $resolvedMethodReport
    hybrid = [bool]$Hybrid
    totalDelegateHeavyMethods = $delegateMethods.Count
    delegateHeavyCandidateCount = $candidateCount
    strictVmCount = $strictCount
    fallbackWrappedCount = $fallbackCount
    skippedCount = $skippedCount
    policyExcludedCount = $policyExcludedCount
    opcodeHistogram = $opHistogram
    signalHistogram = $signalHistogram
    nonStrictMethods = @($blocking | ForEach-Object {
            [ordered]@{
                methodFullName = $_.methodFullName
                outcome = $_.outcome
                firstBlockingReason = $_.firstBlockingReason
                featureFlags = $_.featureFlags
                notableOpcodes = @($_.notableOpcodes)
                delegateSignals = @($_.delegateSignals)
                notableCallTargets = @($_.notableCallTargets)
            }
        })
}

$auditPath = Join-Path ([System.IO.Path]::GetDirectoryName($resolvedMethodReport)) "delegate_audit.json"
$auditPayload | ConvertTo-Json -Depth 8 | Set-Content -Path $auditPath -Encoding UTF8
Write-Host "[delegate-audit] Audit JSON: $auditPath"

if (-not $Hybrid -and $blocking.Count -gt 0) {
    exit 6
}
