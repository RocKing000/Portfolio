# The checks a change must pass, run locally because there is no approved remote or CI service.
#   .\tools\programme\ci.ps1
# Uses its own LocalDB instance, never MSSQLLocalDB, and generated keys in a temporary folder.
$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$instance = 'EKycProg'
$work = Join-Path ([System.IO.Path]::GetTempPath()) "ekyc-ci-$([guid]::NewGuid().ToString('N'))"
$python = Join-Path $root 'ai-engine\.venv\Scripts\python.exe'

& sqllocaldb.exe info $instance | Out-Null
if ($LASTEXITCODE -ne 0) { & sqllocaldb.exe create $instance | Out-Null }
& sqllocaldb.exe start $instance | Out-Null

$env:KYC_TEST_SQL_SERVER = "(localdb)\$instance"
# If anything reads configuration before the test host overrides it, it must still not reach protected data.
$env:ConnectionStrings__KycDatabase = "Server=(localdb)\$instance;Database=EKycProg_Fallback;Trusted_Connection=True;TrustServerCertificate=True"
$env:Storage__RootPath = Join-Path $work 'storage'
$env:Storage__EncryptionKeyFile = Join-Path $work 'storage.key'
$env:Jwt__KeyFile = Join-Path $work 'jwt.key'

$failed = @()
function Step($name, $folder, [scriptblock]$command) {
  Write-Host "== $name" -ForegroundColor Cyan
  Push-Location (Join-Path $root $folder)
  try { & $command; if ($LASTEXITCODE -ne 0) { $script:failed += $name } } finally { Pop-Location }
}

Step 'contracts' '.' { & $python tools\contracts\generate.py --check }
Step '.NET tests' 'backend' { dotnet test -nodeReuse:false -p:UseSharedCompilation=false }
Step 'Python tests' 'ai-engine' { & $python -m pytest -q -p no:cacheprovider }
Step 'Angular tests' 'frontend\angular-app' { npx ng test --watch=false }
Step 'Angular build' 'frontend\angular-app' { npx ng build }

if ($failed) { Write-Host ("FAILED: " + ($failed -join ', ')) -ForegroundColor Red; exit 1 }
Write-Host 'All checks passed.' -ForegroundColor Green
