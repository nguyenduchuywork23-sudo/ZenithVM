param(
    [switch]$Hybrid,
    [switch]$WithSymbols
)

$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$corpusProject = Join-Path $repoRoot "ZenithVM.SemanticCorpus\ZenithVM.SemanticCorpus.csproj"
$protectorProject = Join-Path $repoRoot "ZenithVM.Protector\ZenithVM.Protector.csproj"
$corpusOutDir = Join-Path $repoRoot "ZenithVM.SemanticCorpus\bin\Release\net9.0"
$corpusExe = Join-Path $corpusOutDir "ZenithVM.SemanticCorpus.exe"
$originalJson = Join-Path $corpusOutDir "corpus_original.json"
$protectedJson = Join-Path $corpusOutDir "corpus_protected.json"
$protectLog = Join-Path $corpusOutDir "corpus_vm.log"

Write-Host "[corpus] Building corpus..."
dotnet build $corpusProject -c Release | Out-Host

Write-Host "[corpus] Building protector..."
dotnet build $protectorProject -c Release | Out-Host

if (!(Test-Path $corpusExe)) {
    throw "Corpus executable not found: $corpusExe"
}

Write-Host "[corpus] Running original corpus..."
& $corpusExe --output $originalJson | Out-Host
if ($LASTEXITCODE -ne 0 -or !(Test-Path $originalJson)) {
    throw "Original corpus run failed. exit=$LASTEXITCODE output=$originalJson"
}

$modeArg = if ($Hybrid) { "--hybrid" } else { "--strict-vm" }
$symbolArg = if ($WithSymbols) { "--with-symbols" } else { $null }

Write-Host "[corpus] Protecting corpus in mode $modeArg ..."
if ($null -ne $symbolArg) {
    dotnet run --project $protectorProject -c Release -- $corpusExe $modeArg $symbolArg *> $protectLog
}
else {
    dotnet run --project $protectorProject -c Release -- $corpusExe $modeArg *> $protectLog
}

if ($LASTEXITCODE -ne 0) {
    Write-Host "[corpus] Protector failed with exit=$LASTEXITCODE"
    Write-Host "[corpus] Protector log: $protectLog"
    exit 5
}

$protectedDir = Join-Path $corpusOutDir "zenith_done"
$protectedExe = Join-Path $protectedDir "ZenithVM.SemanticCorpus.exe"
if (!(Test-Path $protectedExe)) {
    throw "Protected executable not found: $protectedExe"
}

Write-Host "[corpus] Running protected corpus..."
& $protectedExe --output $protectedJson | Out-Host
if ($LASTEXITCODE -ne 0 -or !(Test-Path $protectedJson)) {
    Write-Host "[corpus] Protected corpus run failed. exit=$LASTEXITCODE output=$protectedJson"
    Write-Host "[corpus] Protector log: $protectLog"
    exit 4
}

$vmReport = Join-Path $protectedDir "vm_report.json"
$skippedReport = Join-Path $protectedDir "skipped_methods.json"
$fallbackReport = Join-Path $protectedDir "fallback_methods.json"

foreach ($path in @($vmReport, $skippedReport, $fallbackReport)) {
    if (!(Test-Path $path)) {
        throw "Missing report artifact: $path"
    }
}

$origObject = Get-Content $originalJson -Raw | ConvertFrom-Json
$protObject = Get-Content $protectedJson -Raw | ConvertFrom-Json

$origNormalized = $origObject | ConvertTo-Json -Depth 64
$protNormalized = $protObject | ConvertTo-Json -Depth 64

if ($origNormalized -ne $protNormalized) {
    Write-Host "[corpus] MISMATCH: original != protected"
    $origLines = $origNormalized -split "`r?`n"
    $protLines = $protNormalized -split "`r?`n"
    Compare-Object $origLines $protLines -SyncWindow 3 | Select-Object -First 80 | Out-Host
    exit 2
}

$fallbackPayload = Get-Content $fallbackReport -Raw | ConvertFrom-Json
$skippedPayload = Get-Content $skippedReport -Raw | ConvertFrom-Json

if (-not $Hybrid -and ($fallbackPayload.count -gt 0 -or $skippedPayload.count -gt 0)) {
    Write-Host "[corpus] STRICT GATE FAIL: fallback=$($fallbackPayload.count), skipped=$($skippedPayload.count)"
    exit 3
}

Write-Host "[corpus] PASS: outputs match."
Write-Host "[corpus] Original:  $originalJson"
Write-Host "[corpus] Protected: $protectedJson"
Write-Host "[corpus] Reports:   $vmReport, $skippedReport, $fallbackReport"
