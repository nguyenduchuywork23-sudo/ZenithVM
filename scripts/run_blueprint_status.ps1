param(
    [string]$AssemblyPath,
    [switch]$Hybrid,
    [switch]$SkipCorpus,
    [switch]$DelegateAudit
)

$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$corpusScript = Join-Path $repoRoot "scripts\run_semantic_corpus.ps1"
$delegateAuditScript = Join-Path $repoRoot "scripts\run_delegate_audit.ps1"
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

function Get-BlueprintPhase {
    param(
        [string]$Reason
    )

    if ([string]::IsNullOrWhiteSpace($Reason)) {
        return "Unmapped"
    }

    if ($Reason -match "ByRef-like locals|ByRef|Ldloca|Ldarga|Ldflda|Ldelema|Ldind|Stind|Ldobj|Stobj|Initobj|unsupported signature") {
        return "Phase 2 - Ref/Address/ByRef"
    }

    if ($Reason -match "Exception handler|Throw|Rethrow|Leave|Endfinally|EH") {
        return "Phase 3 - EH"
    }

    if ($Reason -match "Generic|MethodSpec|TypeSpec") {
        return "Phase 4 - Generic"
    }

    if ($Reason -match "Ldftn|Calli|delegate|Dispatch|interface|virtual") {
        return "Phase 5 - Dispatch"
    }

    if ($Reason -match "PDB|manifest|blob|packag|resource") {
        return "Phase 7 - Packaging/Hardening"
    }

    return "Unmapped"
}

function Show-ReportSummary {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Name,
        [Parameter(Mandatory = $true)]
        [string]$VmReportPath
    )

    if (-not (Test-Path $VmReportPath)) {
        throw "Missing vm_report.json: $VmReportPath"
    }

    $report = Get-Content $VmReportPath -Raw | ConvertFrom-Json
    Write-Host "[blueprint] $Name"
    Write-Host "  strict=$($report.strictVmCount) fallback=$($report.fallbackWrappedCount) skipped=$($report.skippedCount) candidates=$($report.candidateCount) policyExcluded=$($report.policyExcludedCount)"

    $phaseCounts = @{}
    foreach ($item in $report.featureBlockerCounts.PSObject.Properties) {
        $phase = Get-BlueprintPhase -Reason $item.Name
        if (-not $phaseCounts.ContainsKey($phase)) {
            $phaseCounts[$phase] = 0
        }

        $phaseCounts[$phase] += [int]$item.Value
    }

    if ($phaseCounts.Count -gt 0) {
        Write-Host "  blocker phases:"
        foreach ($kv in $phaseCounts.GetEnumerator() | Sort-Object Value -Descending) {
            Write-Host "    $($kv.Key): $($kv.Value)"
        }
    }

    if ($report.featureBlockerCounts.PSObject.Properties.Count -gt 0) {
        Write-Host "  blocker reasons:"
        foreach ($item in $report.featureBlockerCounts.PSObject.Properties | Sort-Object Value -Descending) {
            Write-Host "    $($item.Name): $($item.Value)"
        }
    }
}

function Invoke-ProtectorAndSummarize {
    param(
        [Parameter(Mandatory = $true)]
        [string]$TargetPath,
        [switch]$UseHybrid
    )

    $managedInputPath = Resolve-ManagedInputPath -InputPath $TargetPath
    $outputDir = Join-Path ([System.IO.Path]::GetDirectoryName($managedInputPath)) "zenith_done"
    $logPath = Join-Path ([System.IO.Path]::GetDirectoryName($managedInputPath)) "blueprint_gate.log"
    $modeArg = if ($UseHybrid) { "--hybrid" } else { "--strict-vm" }

    Write-Host "[blueprint] Protecting target: $managedInputPath ($modeArg)"
    dotnet run --project $protectorProject -c Release -- $managedInputPath $modeArg *> $logPath
    $exitCode = $LASTEXITCODE

    $vmReportPath = Join-Path $outputDir "vm_report.json"
    if (Test-Path $vmReportPath) {
        Show-ReportSummary -Name "Target assembly report" -VmReportPath $vmReportPath
    }
    else {
        Write-Host "[blueprint] No vm_report.json produced for target."
    }

    if (-not $UseHybrid -and (Test-Path $outputDir)) {
        $pdbFiles = Get-ChildItem $outputDir -Filter *.pdb -File -ErrorAction SilentlyContinue
        if ($pdbFiles.Count -gt 0) {
            Write-Host "[blueprint] Release hygiene failure: PDB files present in strict output."
            foreach ($pdb in $pdbFiles) {
                Write-Host "  $($pdb.Name)"
            }

            if ($exitCode -eq 0) {
                $exitCode = 8
            }
        }
    }

    Write-Host "[blueprint] Protector log: $logPath"
    return [pscustomobject]@{
        ExitCode = $exitCode
        OutputDir = $outputDir
        VmReportPath = $vmReportPath
        MethodReportPath = (Join-Path $outputDir "zenith_method_report.json")
        LogPath = $logPath
    }
}

function Invoke-DelegateAuditIfRequested {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Name,
        [Parameter(Mandatory = $true)]
        [string]$MethodReportPath,
        [switch]$UseHybrid
    )

    if (-not $DelegateAudit) {
        return 0
    }

    if (-not (Test-Path $MethodReportPath)) {
        throw "Missing method report for delegate audit: $MethodReportPath"
    }

    Write-Host "[blueprint] Running delegate audit for $Name..."
    & $delegateAuditScript -MethodReportPath $MethodReportPath -Hybrid:$UseHybrid
    return $LASTEXITCODE
}

$overallExitCode = 0

if (-not $SkipCorpus) {
    Write-Host "[blueprint] Running semantic corpus..."
    if ($Hybrid) {
        & $corpusScript -Hybrid
    }
    else {
        & $corpusScript
    }

    $corpusExit = $LASTEXITCODE
    $corpusReport = Join-Path $repoRoot "ZenithVM.SemanticCorpus\bin\Release\net9.0\zenith_done\vm_report.json"
    $corpusMethodReport = Join-Path $repoRoot "ZenithVM.SemanticCorpus\bin\Release\net9.0\zenith_done\zenith_method_report.json"
    if (Test-Path $corpusReport) {
        Show-ReportSummary -Name "Semantic corpus report" -VmReportPath $corpusReport
    }

    $corpusAuditExit = Invoke-DelegateAuditIfRequested -Name "semantic corpus" -MethodReportPath $corpusMethodReport -UseHybrid:$Hybrid
    if ($corpusAuditExit -ne 0 -and $overallExitCode -eq 0) {
        $overallExitCode = $corpusAuditExit
    }

    if ($corpusExit -ne 0 -and $overallExitCode -eq 0) {
        $overallExitCode = $corpusExit
    }
}

if (-not [string]::IsNullOrWhiteSpace($AssemblyPath)) {
    $targetResult = Invoke-ProtectorAndSummarize -TargetPath $AssemblyPath -UseHybrid:$Hybrid
    $targetAuditExit = Invoke-DelegateAuditIfRequested -Name "target assembly" -MethodReportPath $targetResult.MethodReportPath -UseHybrid:$Hybrid
    if ($targetAuditExit -ne 0 -and $overallExitCode -eq 0) {
        $overallExitCode = $targetAuditExit
    }

    if ($targetResult.ExitCode -ne 0 -and $overallExitCode -eq 0) {
        $overallExitCode = $targetResult.ExitCode
    }
}

if ($overallExitCode -ne 0) {
    exit $overallExitCode
}
