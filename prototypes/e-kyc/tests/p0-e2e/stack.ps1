param([ValidateSet('start','stop','teardown')][string]$Command = 'start')
# Disposable stack for the P0 end-to-end validation. SYNTHETIC data only.
#   SQL      : its own LocalDB instance (EKycP0E2E), database EKyc_P0E2E. The shared MSSQLLocalDB instance, which holds EKyc and
#              EKyc_OcrDemo, is never started, named or connected to by this script.
#   Files    : everything (database files, evidence, keys, logs) lives in tests\p0-e2e\.state
#   Ports    : web 4310, API 5190, processing 8110 (the existing isolated stack uses 4300/5180/8100)
# 'stop' ends the processes this script started. 'teardown' also drops the database, deletes the instance and removes .state.
$ErrorActionPreference = 'Stop'
$instance = 'EKycP0E2E'; $database = 'EKyc_P0E2E'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$demo = Join-Path $PSScriptRoot '.state'
$pids = Join-Path $demo 'pids.txt'
$server = "(localdb)\$instance"

# Guards: refuse anything that could reach an existing database or folder.
if ($instance -ieq 'MSSQLLocalDB' -or $database -in @('EKyc', 'EKyc_OcrDemo')) { throw 'refusing: a protected database or instance is named' }
if (-not ([IO.Path]::GetFullPath($demo)).StartsWith([IO.Path]::GetFullPath((Join-Path $root 'tests\p0-e2e')), [StringComparison]::OrdinalIgnoreCase)) { throw 'refusing: state folder is outside tests\p0-e2e' }

function Stop-Mine {
  if (Test-Path $pids) {
    foreach ($id in Get-Content $pids) {
      $proc = Get-Process -Id $id -ErrorAction SilentlyContinue
      if ($proc -and $proc.ProcessName -match '^(python|pythonw|dotnet|node)$') { & taskkill.exe /PID $id /T /F | Out-Null }
    }
    Remove-Item $pids -Confirm:$false
  }
}
if ($Command -eq 'stop') { Stop-Mine; 'stopped'; return }
if ($Command -eq 'teardown') {
  Stop-Mine
  & sqllocaldb.exe stop $instance | Out-Null
  & sqllocaldb.exe delete $instance | Out-Null
  if (Test-Path $demo) { Remove-Item $demo -Recurse -Force -Confirm:$false }
  'torn down'; return
}

New-Item -ItemType Directory -Force -Path $demo, (Join-Path $demo 'storage'), (Join-Path $demo 'logs'), (Join-Path $demo 'db') | Out-Null
$secret = Join-Path $demo 'admin.txt'
if (-not (Test-Path $secret)) { Set-Content -Path $secret -Value ('P0e2e!' + [guid]::NewGuid().ToString('N')) -Encoding ascii }
$password = (Get-Content $secret -Raw).Trim()
# Decision D11: one key for the API and the processing service of this throw-away stack.
$serviceKeyFile = Join-Path $demo 'service.key'
if (-not (Test-Path $serviceKeyFile)) { Set-Content -Path $serviceKeyFile -Value ([guid]::NewGuid().ToString('N') + [guid]::NewGuid().ToString('N')) -Encoding ascii }
$env:EKYC_SERVICE_KEY = (Get-Content $serviceKeyFile -Raw).Trim()
# Decision D7: this stack is an isolated synthetic test environment, so mock providers may answer, labelled SIMULATED.
$env:EKYC_SYNTHETIC_TEST_MODE = 'true'

& sqllocaldb.exe create $instance -s | Out-Null
& sqllocaldb.exe start $instance | Out-Null
$mdf = Join-Path $demo "db\$database.mdf"; $ldf = Join-Path $demo "db\${database}_log.ldf"
& sqlcmd -b -S $server -Q "IF DB_ID('$database') IS NULL CREATE DATABASE $database ON (NAME = $database, FILENAME = '$mdf') LOG ON (NAME = ${database}_log, FILENAME = '$ldf')" | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'could not create or reach the disposable database' }

$env:ConnectionStrings__KycDatabase = "Server=$server;Database=$database;Trusted_Connection=True;MultipleActiveResultSets=true;TrustServerCertificate=True"
$env:Storage__RootPath = Join-Path $demo 'storage'
$env:Storage__EncryptionKeyFile = Join-Path $demo 'evidence.key'
$env:Jwt__KeyFile = Join-Path $demo 'jwt.key'
$env:Seed__CredentialsFile = Join-Path $demo 'seeded-credentials.txt'
$env:Seed__AdminPassword = $password
$env:Seed__OperatorPassword = $password
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:ASPNETCORE_URLS = 'http://localhost:5190'
$env:Processing__BaseUrl = 'http://127.0.0.1:8110/'
$env:Cors__AllowedOrigins__0 = 'http://localhost:4310'
$env:EKYC_AI_PORT = '8110'
$env:PYTHONUNBUFFERED = '1'
$env:NG_CLI_ANALYTICS = 'false'

$proxy = @{}; foreach ($p in '/api','/health','/swagger') { $proxy[$p] = @{ target = 'http://localhost:5190'; secure = $false; changeOrigin = $false } }
$proxyFile = Join-Path $demo 'proxy.conf.json'
[IO.File]::WriteAllText($proxyFile, ($proxy | ConvertTo-Json -Depth 4))

function Start-One($name, $file, $argList, $cwd) {
  $p = Start-Process -FilePath $file -ArgumentList $argList -WorkingDirectory $cwd -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput (Join-Path $demo "logs\$name.log") -RedirectStandardError (Join-Path $demo "logs\$name.err.log")
  [IO.File]::AppendAllText($pids, "$($p.Id)`r`n")
}
function Wait-Url($url, $seconds) {
  $until = (Get-Date).AddSeconds($seconds)
  while ((Get-Date) -lt $until) {
    try { if ((Invoke-WebRequest -Uri $url -UseBasicParsing -TimeoutSec 5).StatusCode -eq 200) { "ready $url"; return } } catch { }
    Start-Sleep -Milliseconds 750
  }
  throw "not ready: $url"
}
Start-One 'processing' "$root\ai-engine\.venv\Scripts\python.exe" @('main.py') "$root\ai-engine"
Wait-Url 'http://127.0.0.1:8110/api/v1/ocr/readiness' 240
Start-One 'api' 'dotnet' @("`"$root\backend\Kyc.API\bin\Debug\net10.0\Kyc.API.dll`"") "$root\backend\Kyc.API"
Wait-Url 'http://localhost:5190/health' 180
Start-One 'web' 'node' @("`"$root\frontend\angular-app\node_modules\@angular\cli\bin\ng.js`"",'serve','--port','4310','--host','localhost','--no-open','--proxy-config',"`"$proxyFile`"") "$root\frontend\angular-app"
Wait-Url 'http://localhost:4310/' 300
