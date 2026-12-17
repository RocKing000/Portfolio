<#
 NON-PRODUCTION E-KYC. Starts the processing service, the API and the web server on localhost, with a database, storage and keys of
 their own under ..\data. It never uses the development or preserved databases (EKyc, EKyc_OcrDemo, EKyc_Local) or the storage and
 .local folders of a source checkout. Live routing stays disabled (compiled in). Synthetic data only.
 -SimulatedProviders  explicit opt-in: lets the processing service answer with SIMULATED mock results. They are labelled, and the
                      decision gate treats them as not verified.
#>
param(
  [Parameter(Mandatory)][string]$PythonExe,                 # a Python 3.11 that has requirements-runtime.txt installed
  [int]$WebPort = 4400, [int]$ApiPort = 5480, [int]$ProcessingPort = 8400,
  [switch]$SimulatedProviders
)
$ErrorActionPreference = 'Stop'
$Pkg = Split-Path -Parent $PSScriptRoot
$Data = Join-Path $Pkg 'data'; $Logs = Join-Path $Data 'logs'; $Keys = Join-Path $Data 'keys'; $Run = Join-Path $Data 'run'
New-Item -ItemType Directory -Force -Path $Logs, $Keys, $Run, (Join-Path $Data 'db'), (Join-Path $Data 'storage'), (Join-Path $Data 'tmp') | Out-Null
if (Test-Path (Join-Path $Run 'pids.json')) { throw 'Already started (data\run\pids.json exists). Run Stop-NonProduction.ps1 first.' }
foreach ($p in $WebPort, $ApiPort, $ProcessingPort) { if (Get-NetTCPConnection -LocalPort $p -State Listen -ErrorAction SilentlyContinue) { throw "Port $p is in use. Choose another with -WebPort / -ApiPort / -ProcessingPort." } }

function New-Secret([int]$n) { $b = New-Object byte[] $n; $r = [Security.Cryptography.RandomNumberGenerator]::Create(); try { $r.GetBytes($b) } finally { $r.Dispose() }; [Convert]::ToBase64String($b) }
function Get-Or-Create([string]$file, [int]$n) { if (-not (Test-Path $file)) { [IO.File]::WriteAllText($file, (New-Secret $n)) }; ([IO.File]::ReadAllText($file)).Trim() }

# Own LocalDB instance and database file.
$Instance = 'EKycNonProd'
if (@(& sqllocaldb info) -notcontains $Instance) { & sqllocaldb create $Instance | Out-Null }   # `sqllocaldb info NAME` exits 0 for an unknown name, so list instead
& sqllocaldb start $Instance | Out-Null
$mdf = Join-Path $Data 'db\EKycNonProd.mdf'

$env:ASPNETCORE_ENVIRONMENT = 'NonProduction'
$env:ASPNETCORE_URLS = "http://localhost:$ApiPort"
$env:ConnectionStrings__KycDatabase = "Server=(localdb)\$Instance;Database=EKycNonProd;AttachDbFilename=$mdf;Trusted_Connection=True;MultipleActiveResultSets=true;TrustServerCertificate=True"
$env:Storage__RootPath = Join-Path $Data 'storage'
$env:Storage__EncryptionKey = Get-Or-Create (Join-Path $Keys 'evidence.key') 32
$env:Jwt__SigningKey = Get-Or-Create (Join-Path $Keys 'jwt.key') 64
$env:EKYC_SERVICE_KEY = Get-Or-Create (Join-Path $Keys 'service.key') 32
$env:Cors__AllowedOrigins__0 = "http://localhost:$WebPort"
$env:Processing__BaseUrl = "http://127.0.0.1:$ProcessingPort/"
$env:EKYC_AI_PORT = "$ProcessingPort"
$env:TEMP = Join-Path $Data 'tmp'; $env:TMP = $env:TEMP
$cred = Join-Path $Data 'credentials.txt'
$adminPw = Get-Or-Create (Join-Path $Keys 'admin.pw') 18; $opPw = Get-Or-Create (Join-Path $Keys 'operator.pw') 18
$env:Seed__AdminPassword = $adminPw; $env:Seed__OperatorPassword = $opPw
[IO.File]::WriteAllText($cred, "NON-PRODUCTION accounts (local only)`r`nadmin / $adminPw`r`noperator / $opPw`r`n")
if ($SimulatedProviders) { $env:EKYC_SYNTHETIC_TEST_MODE = 'true' } else { Remove-Item Env:EKYC_SYNTHETIC_TEST_MODE -ErrorAction SilentlyContinue }
$env:PYTHONUNBUFFERED = '1'

function Start-One($file, $argList, $cwd, $name) {
  Start-Process -FilePath $file -ArgumentList $argList -WorkingDirectory $cwd -WindowStyle Hidden -PassThru `
    -RedirectStandardOutput (Join-Path $Logs "$name.log") -RedirectStandardError (Join-Path $Logs "$name.err.log")
}
function Wait-Url($url, $sec) { $end = (Get-Date).AddSeconds($sec); while ((Get-Date) -lt $end) { try { if ((Invoke-WebRequest $url -UseBasicParsing -TimeoutSec 3).StatusCode -eq 200) { return } } catch {}; Start-Sleep -Seconds 1 }; throw "Not healthy: $url (see $Logs)" }

$started = @()
try {
  $ai = Start-One $PythonExe @('main.py') (Join-Path $Pkg 'ai-engine') 'processing'; $started += @{ name = 'processing'; pid = $ai.Id; port = $ProcessingPort }
  Wait-Url "http://127.0.0.1:$ProcessingPort/health" 120
  $api = Start-One 'dotnet' @('"' + (Join-Path $Pkg 'app\Kyc.API.dll') + '"') (Join-Path $Pkg 'app') 'api'; $started += @{ name = 'api'; pid = $api.Id; port = $ApiPort }
  Wait-Url "http://localhost:$ApiPort/health/live" 120
  $env:WEB_PORT = "$WebPort"; $env:API_PORT = "$ApiPort"
  $web = Start-One 'node' @('"' + (Join-Path $Pkg 'web\serve.mjs') + '"') (Join-Path $Pkg 'web') 'web'; $started += @{ name = 'web'; pid = $web.Id; port = $WebPort }
  Wait-Url "http://localhost:$WebPort/" 60
} catch {
  foreach ($s in $started) { Stop-Process -Id $s.pid -Force -ErrorAction SilentlyContinue }
  throw
}
($started | ConvertTo-Json) | Set-Content (Join-Path $Run 'pids.json')
Write-Host "NON-PRODUCTION E-KYC is running. Web: http://localhost:$WebPort/  Accounts: $cred"
if ($SimulatedProviders) { Write-Host 'SIMULATED providers are ON. Results are labelled SIMULATED and never count as verified.' -ForegroundColor Yellow }
