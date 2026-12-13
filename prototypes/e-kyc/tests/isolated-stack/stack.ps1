param([ValidateSet('start','stop')][string]$Command = 'start')
# Isolated test stack for SYNTHETIC data: ports 4300 / 5180 / 8100, database EKyc_OcrDemo, own storage, keys and password.
# Everything it writes stays in .state next to this script. See README.md.
$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$demo = Join-Path $PSScriptRoot '.state'
$pids = Join-Path $demo 'pids.txt'
if ($Command -eq 'stop') {
  if (Test-Path $pids) { foreach ($id in Get-Content $pids) { & taskkill.exe /PID $id /T /F | Out-Null }; Remove-Item $pids -Confirm:$false }
  'stopped'; return
}
New-Item -ItemType Directory -Force -Path $demo, (Join-Path $demo 'storage'), (Join-Path $demo 'logs'), (Join-Path $demo 'db') | Out-Null
$secret = Join-Path $demo 'admin.txt'
if (-not (Test-Path $secret)) { Set-Content -Path $secret -Value ('Demo!' + [guid]::NewGuid().ToString('N')) -Encoding ascii }
$password = (Get-Content $secret -Raw).Trim()

# A new database is created here, so that its files do not land in the user profile. The API then applies the migrations.
$mdf = Join-Path $demo 'db\EKyc_OcrDemo.mdf'
$ldf = Join-Path $demo 'db\EKyc_OcrDemo_log.ldf'
& sqlcmd -b -S '(localdb)\MSSQLLocalDB' -Q "IF DB_ID('EKyc_OcrDemo') IS NULL CREATE DATABASE EKyc_OcrDemo ON (NAME = EKyc_OcrDemo, FILENAME = '$mdf') LOG ON (NAME = EKyc_OcrDemo_log, FILENAME = '$ldf')" | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'could not create or reach the test database' }

# Everything stateful is redirected: nothing of the development database, storage, keys or credentials file is used.
# The processing service accepts only callers with this key. This is a synthetic test stack, so mock providers may answer.
$env:EKYC_SERVICE_KEY = [guid]::NewGuid().ToString('N') + [guid]::NewGuid().ToString('N')
$env:EKYC_SYNTHETIC_TEST_MODE = 'true'
$env:ConnectionStrings__KycDatabase = 'Server=(localdb)\MSSQLLocalDB;Database=EKyc_OcrDemo;Trusted_Connection=True;MultipleActiveResultSets=true;TrustServerCertificate=True'
$env:Storage__RootPath = Join-Path $demo 'storage'
$env:Storage__EncryptionKeyFile = Join-Path $demo 'evidence.key'
$env:Jwt__KeyFile = Join-Path $demo 'jwt.key'
$env:Seed__CredentialsFile = Join-Path $demo 'seeded-credentials.txt'
$env:Seed__AdminPassword = $password
$env:Seed__OperatorPassword = $password
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:ASPNETCORE_URLS = 'http://localhost:5180'
$env:Processing__BaseUrl = 'http://127.0.0.1:8100/'
$env:Cors__AllowedOrigins__0 = 'http://localhost:4300'
$env:EKYC_AI_PORT = '8100'
$env:PYTHONUNBUFFERED = '1'
$env:NG_CLI_ANALYTICS = 'false'

$proxy = @{}; foreach ($p in '/api','/health','/swagger') { $proxy[$p] = @{ target = 'http://localhost:5180'; secure = $false; changeOrigin = $false } }
$proxyFile = Join-Path $demo 'proxy.conf.json'
[IO.File]::WriteAllText($proxyFile, ($proxy | ConvertTo-Json -Depth 4))

function Start-One($name, $file, $argList, $cwd) {
  $p = Start-Process -FilePath $file -ArgumentList $argList -WorkingDirectory $cwd -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput (Join-Path $demo "logs\$name.log") -RedirectStandardError (Join-Path $demo "logs\$name.err.log")
  for ($i = 0; ; $i++) { try { [IO.File]::AppendAllText($pids, "$($p.Id)`r`n"); break } catch { if ($i -ge 20) { throw }; Start-Sleep -Milliseconds 300 } }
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
Wait-Url 'http://127.0.0.1:8100/api/v1/ocr/readiness' 240
Start-One 'api' 'dotnet' @("`"$root\backend\Kyc.API\bin\Debug\net10.0\Kyc.API.dll`"") "$root\backend\Kyc.API"
Wait-Url 'http://localhost:5180/health' 180
Start-One 'web' 'node' @("`"$root\frontend\angular-app\node_modules\@angular\cli\bin\ng.js`"",'serve','--port','4300','--host','localhost','--no-open','--proxy-config',"`"$proxyFile`"") "$root\frontend\angular-app"
Wait-Url 'http://localhost:4300/' 300
