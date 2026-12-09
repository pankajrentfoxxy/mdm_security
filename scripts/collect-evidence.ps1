<#
  Phase 1 physical-device evidence (read-only). Prints the facts the test record needs; changes nothing.
  Usage: powershell -ExecutionPolicy Bypass -File scripts/collect-evidence.ps1 [-AgentExe <path to RdcAgent.exe>]
#>
param([string]$AgentExe = "$env:ProgramFiles\RentFoxxy\Device Control Agent\RdcAgent.exe")

$bios = Get-CimInstance Win32_BIOS
$cs = Get-CimInstance Win32_ComputerSystem
$serial = [string]$bios.SerialNumber
[ordered]@{
  collected_at_utc = (Get-Date).ToUniversalTime().ToString('o')
  manufacturer     = $cs.Manufacturer
  model            = $cs.Model
  serial_masked    = if ($serial.Length -gt 4) { $serial.Substring(0, 4) + ('*' * ($serial.Length - 4)) } else { '****' }
  bios_version     = $bios.SMBIOSBIOSVersion
  os               = (Get-CimInstance Win32_OperatingSystem).Caption
  tpm              = (& tpmtool getdeviceinformation 2>$null | Select-String 'TPM Present|TPM Version' | ForEach-Object { $_.Line.Trim() }) -join '; '
  service          = if ($svc = Get-Service RdcAgent -ErrorAction SilentlyContinue) { "$($svc.DisplayName): $($svc.Status), $($svc.StartType)" } else { 'not installed (dev user-scope run)' }
  listening_ports  = @(Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue |
                       Where-Object { (Get-Process -Id $_.OwningProcess -ErrorAction SilentlyContinue).ProcessName -eq 'RdcAgent' }).Count
} | ConvertTo-Json

if (Test-Path $AgentExe) {
  "`n--- allow-listed payloads this agent sends (RdcAgent.exe --collect) ---"
  & $AgentExe --collect
}
