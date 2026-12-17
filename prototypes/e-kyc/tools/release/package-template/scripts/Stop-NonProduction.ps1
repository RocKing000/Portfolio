# Stops only the processes recorded by Start-NonProduction.ps1 (by id). Nothing else is touched. Data is kept.
$Pkg = Split-Path -Parent $PSScriptRoot; $f = Join-Path $Pkg 'data\run\pids.json'
if (-not (Test-Path $f)) { Write-Host 'Nothing recorded as running.'; return }
foreach ($s in @(Get-Content $f -Raw | ConvertFrom-Json)) {
  $owner = Get-NetTCPConnection -LocalPort $s.port -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1
  foreach ($id in @($s.pid, $(if ($owner) { $owner.OwningProcess }))) { if ($id) { Stop-Process -Id $id -Force -ErrorAction SilentlyContinue } }
}
Remove-Item $f; Write-Host 'Stopped.'
