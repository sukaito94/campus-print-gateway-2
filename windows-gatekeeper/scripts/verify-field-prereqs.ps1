param(
    [string]$LinuxUrl = ""
)

$ErrorActionPreference = "Continue"

Write-Host "=== Campus Print Gatekeeper - Windows Field Prereqs Check (Read-Only) ===" -ForegroundColor Cyan

# 1. User privilege level (Standard User vs Administrator)
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
$isAdmin = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
Write-Host ("Current User       : {0} (ElevatedAdmin={1})" -f $identity.Name, $isAdmin)

# 2. .NET SDK / Runtime
if (Get-Command dotnet -ErrorAction SilentlyContinue) {
    Write-Host "--- .NET Runtimes ---"
    dotnet --list-runtimes
} else {
    Write-Warning "dotnet CLI not found in PATH. Use a published CampusPrint.Gatekeeper.Diagnostics.exe or install .NET 10 Runtime."
}

# 3. Installed Printers
Write-Host "--- Installed Windows Printers ---"
Get-Printer | Select-Object Name, DriverName, PortName, PrinterStatus, Shared | Format-Table -AutoSize

# 4. PrintService Operational Event Log state (read-only)
Write-Host "--- Microsoft-Windows-PrintService/Operational Status ---"
wevtutil gl "Microsoft-Windows-PrintService/Operational" | Select-String -Pattern "enabled:|maxSize:"

# 5. Optional Linux Accounting server connectivity probe
if (-not [string]::IsNullOrWhiteSpace($LinuxUrl)) {
    $healthUri = ($LinuxUrl.TrimEnd('/')) + "/health"
    Write-Host "--- Probing Linux Accounting Health: $healthUri ---"
    try {
        $resp = Invoke-RestMethod -Uri $healthUri -Method Get -TimeoutSec 5
        Write-Host ("Health OK: {0}" -f ($resp | ConvertTo-Json -Compress)) -ForegroundColor Green
    } catch {
        Write-Warning "Failed to reach ${healthUri}: $($_.Exception.Message)"
    }
}

Write-Host "Done (read-only check; no Windows settings were modified)." -ForegroundColor Cyan
