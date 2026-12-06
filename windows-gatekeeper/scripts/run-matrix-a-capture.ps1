param(
    [Parameter(Mandatory = $true)]
    [string]$PrinterName,

    [string]$DiagnosticsExe = ".\CampusPrint.Gatekeeper.Diagnostics.exe",

    [string]$OutputRoot = ".\field_data",

    [int]$SinceMinutes = 120
)

$ErrorActionPreference = "Stop"

if (-not (Test-Path $DiagnosticsExe)) {
    throw "Diagnostics binary not found at '$DiagnosticsExe'. Build/publish first or pass -DiagnosticsExe."
}

# Check PrintService/Operational log state without altering settings automatically
$logInfo = wevtutil gl "Microsoft-Windows-PrintService/Operational" 2>&1
if ($logInfo -match "enabled:\s*false") {
    Write-Warning "Microsoft-Windows-PrintService/Operational is currently DISABLED. Event 307 will be empty until an admin enables it via: wevtutil sl Microsoft-Windows-PrintService/Operational /e:true"
}

$stamp = (Get-Date).ToUniversalTime().ToString("yyyyMMddTHHmmssZ")
$runDir = Join-Path $OutputRoot ("matrix_a_" + $stamp)
New-Item -ItemType Directory -Path $runDir -Force | Out-Null

$spoolerJsonl = Join-Path $runDir "spooler.jsonl"
$event307Jsonl = Join-Path $runDir "event307.jsonl"
$comparisonCsv = Join-Path $runDir "comparison.csv"

Write-Host "Output folder: $runDir" -ForegroundColor Cyan
Write-Host "Starting Spooler watcher for '$PrinterName'. Perform Matrix A test prints now, then press Ctrl+C when finished..." -ForegroundColor Yellow

try {
    & $DiagnosticsExe watch-spooler --printer $PrinterName --output $spoolerJsonl
} catch {
    Write-Host "Spooler watcher stopped."
}

Write-Host "Collecting Event ID 307 records (last $SinceMinutes min)..." -ForegroundColor Cyan
& $DiagnosticsExe read-event307 --printer $PrinterName --since-minutes $SinceMinutes --output $event307Jsonl

if ((Test-Path $spoolerJsonl) -and (Test-Path $event307Jsonl)) {
    Write-Host "Correlating Spooler + Event 307 -> $comparisonCsv" -ForegroundColor Cyan
    & $DiagnosticsExe correlate --spooler $spoolerJsonl --event307 $event307Jsonl --output $comparisonCsv
    Write-Host "Done! Open $comparisonCsv and fill in physical_sheets_observed_by_tester manually." -ForegroundColor Green
} else {
    Write-Warning "Missing spooler.jsonl or event307.jsonl; skipping correlation."
}
