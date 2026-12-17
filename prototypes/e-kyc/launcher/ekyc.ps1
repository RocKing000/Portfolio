<#
  E-KYC local launcher (Windows PowerShell 5.1+). Called by Start-KYC.bat / Stop-KYC.bat / Setup-KYC.bat.

    ekyc.ps1 setup    -> check prerequisites, create Python venv, npm install, build the API
    ekyc.ps1 start    -> setup (only what is missing), start the 3 services, wait for health, open browser
    ekyc.ps1 stop     -> stop ONLY the processes this launcher started (tracked in .local\run\pids.json)
    ekyc.ps1 status   -> show tracked processes and health
    ekyc.ps1 staff .. -> staff accounts and second-approval authority on the local database (start once first), e.g.
                         staff list | staff set-person admin EMP-001 | staff create-approver priya EMP-002 "Priya S"

  Nothing here uses fixed sleeps to decide readiness: every service is polled over HTTP until healthy
  (or its process dies / the timeout elapses, in which case the tail of its log is printed).
#>
param(
  [Parameter(Position = 0)][ValidateSet('start', 'stop', 'status', 'setup', 'staff')][string]$Command = 'start',
  [Parameter(Position = 1, ValueFromRemainingArguments = $true)][string[]]$StaffArgs = @(),
  [switch]$NoBrowser,
  [ValidateRange(1024, 65535)][int]$WebPort = 4200,         # Angular frontend (the URL you open)
  [ValidateRange(1024, 65535)][int]$ApiPort = 5080,         # ASP.NET Core API
  [ValidateRange(1024, 65535)][int]$ProcessingPort = 8000,  # Python processing service
  [ValidateRange(1, 256)][int]$MemoryLimitGB = 8            # hard cap for the backend (API + Python service) combined
)

$ErrorActionPreference = 'Stop'
$Root      = Split-Path -Parent $PSScriptRoot
$LocalDir  = Join-Path $Root '.local'
$RunDir    = Join-Path $LocalDir 'run'
$LogDir    = Join-Path $LocalDir 'logs'
$PidFile   = Join-Path $RunDir 'pids.json'
$LauncherLog = Join-Path $LogDir 'launcher.log'
$PortsFile = Join-Path $RunDir 'ports.json'
$ProxyFile = Join-Path $RunDir 'proxy.conf.json'

# stop/status reuse the ports of the last start unless ports are given explicitly.
if ($Command -in @('stop', 'status') -and (Test-Path $PortsFile)) {
  $saved = Get-Content $PortsFile -Raw | ConvertFrom-Json
  foreach ($k in 'WebPort', 'ApiPort', 'ProcessingPort') {
    if (-not $PSBoundParameters.ContainsKey($k) -and $saved.$k) { Set-Variable -Name $k -Value ([int]$saved.$k) }
  }
}

$AiDir     = Join-Path $Root 'ai-engine'
$ApiDir    = Join-Path $Root 'backend\Kyc.API'
$WebDir    = Join-Path $Root 'frontend\angular-app'
$VenvPy    = Join-Path $AiDir '.venv\Scripts\python.exe'
$ApiDll    = Join-Path $ApiDir 'bin\Debug\net10.0\Kyc.API.dll'
$NgCli     = Join-Path $WebDir 'node_modules\@angular\cli\bin\ng.js'

# The launcher's database is a pair of files under .local\data, on a LocalDB instance of its own, with its own evidence
# folder, encryption key and account file. A database given in ConnectionStrings__KycDatabase is used instead, with the
# folders of appsettings.json.
$DbInstance   = 'EKycLocal'
$DbName       = 'EKyc_Local'
$DataDir      = Join-Path $LocalDir 'data'
$UseLocalData = -not $env:ConnectionStrings__KycDatabase

$Services = @(
  # The OCR engine loads its local model files in the background after the service starts; /api/v1/ocr/readiness
  # answers 200 only once it is READY (503 while loading or if it failed - the log then says why).
  @{ Name = 'processing'; Title = 'Python processing service'; Port = $ProcessingPort; Health = @("http://127.0.0.1:$ProcessingPort/health", "http://127.0.0.1:$ProcessingPort/api/v1/ocr/readiness"); TimeoutSec = 180 },
  @{ Name = 'api';        Title = 'ASP.NET Core API';          Port = $ApiPort; Health = @("http://localhost:$ApiPort/health/live", "http://localhost:$ApiPort/health"); TimeoutSec = 120 },
  @{ Name = 'web';        Title = 'Angular frontend';          Port = $WebPort; Health = @("http://localhost:$WebPort/"); TimeoutSec = 240 }
)
$AppUrl = "http://localhost:$WebPort/"

New-Item -ItemType Directory -Force -Path $RunDir, $LogDir | Out-Null

# Append text with FileShare.ReadWrite and a short retry: virus scanners / indexers briefly lock fresh files.
function Add-LogText([string]$path, [string[]]$lines) {
  $text = ($lines -join "`r`n") + "`r`n"
  $bytes = [System.Text.Encoding]::UTF8.GetBytes($text)
  for ($i = 0; $i -lt 20; $i++) {
    try {
      $fs = [System.IO.File]::Open($path, [System.IO.FileMode]::Append, [System.IO.FileAccess]::Write, [System.IO.FileShare]::ReadWrite)
      try { $fs.Write($bytes, 0, $bytes.Length) } finally { $fs.Dispose() }
      return
    } catch [System.IO.IOException] { Start-Sleep -Milliseconds 150 }
  }
}

function Write-Log([string]$msg, [string]$level = 'INFO') {
  $line = '{0:yyyy-MM-dd HH:mm:ss} [{1}] {2}' -f (Get-Date), $level, $msg
  Add-LogText $LauncherLog @($line)
  $color = @{ INFO = 'Gray'; OK = 'Green'; WARN = 'Yellow'; ERROR = 'Red'; STEP = 'Cyan' }[$level]
  Write-Host ('  ' + $msg) -ForegroundColor $color
}

function Fail([string]$msg) { throw [System.InvalidOperationException]::new($msg) }

# Run a native command without PowerShell 5.1 turning its stderr output into terminating errors.
function Invoke-Native([scriptblock]$nativeCommand) {
  $prev = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
  try { & $nativeCommand } finally { $ErrorActionPreference = $prev }
}

# process tracking
function Read-Tracked {
  if (-not (Test-Path $PidFile)) { return @() }
  try { return @(Get-Content $PidFile -Raw | ConvertFrom-Json) } catch { return @() }
}

function Save-Tracked($entries) {
  if (@($entries).Count -eq 0) { Remove-Item $PidFile -ErrorAction SilentlyContinue; return }
  $json = ConvertTo-Json -InputObject @($entries)
  # A virus scanner or indexer can hold the file open for a moment; a lost write would leave a started service
  # untracked (and then Stop-KYC could not stop it), so retry briefly before giving up.
  for ($i = 1; ; $i++) {
    # Retry on ANY failure (a scanner can also surface as 'Stream was not readable'), and write whole-file at once.
    try { [System.IO.File]::WriteAllText($PidFile, $json, (New-Object System.Text.UTF8Encoding($false))); return }
    catch { if ($i -ge 20) { throw }; Start-Sleep -Milliseconds 250 }
  }
}

# A tracked PID only counts if the live process has the same start time (guards against PID reuse).
function Get-TrackedProcess($entry) {
  $p = Get-Process -Id $entry.pid -ErrorAction SilentlyContinue
  if (-not $p) { return $null }
  try { if ($p.StartTime.ToString('o') -ne $entry.started) { return $null } } catch { return $null }
  return $p
}

function Stop-Tracked($entry) {
  if (Get-TrackedProcess $entry) {
    Invoke-Native { & taskkill.exe /PID $entry.pid /T /F 2>&1 | Out-Null }
    Write-Log ("Stopped {0} (PID {1})" -f $entry.name, $entry.pid) 'OK'
  } else {
    Write-Log ("{0} (PID {1}) was not running" -f $entry.name, $entry.pid)
  }
}

function Test-PortInUse([int]$port) {
  $c = Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue
  return [bool]$c
}

function Get-PortOwner([int]$port) {
  $c = Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1
  if (-not $c) { return $null }
  $p = Get-Process -Id $c.OwningProcess -ErrorAction SilentlyContinue
  if ($p) { return '{0} (PID {1})' -f $p.ProcessName, $p.Id }
  return 'PID ' + $c.OwningProcess
}

function Test-Http([string]$url) {
  try {
    $r = Invoke-WebRequest -Uri $url -UseBasicParsing -TimeoutSec 5
    return ($r.StatusCode -ge 200 -and $r.StatusCode -lt 300)
  } catch { return $false }
}

# setup
function Assert-Command([string]$name, [string]$hint) {
  $c = Get-Command $name -ErrorAction SilentlyContinue
  if (-not $c) { Fail "$name was not found on PATH. $hint" }
  return $c.Source
}

function Invoke-Checked([string]$what, [scriptblock]$block, [string]$log) {
  Write-Log $what 'STEP'
  $output = Invoke-Native { & $block 2>&1 | ForEach-Object { "$_" } }
  $code = $LASTEXITCODE
  Add-LogText $log (@("---- $what ($(Get-Date -Format s))") + @($output))
  $global:LASTEXITCODE = $code
  if ($LASTEXITCODE -ne 0) { Fail "$what failed (exit $LASTEXITCODE). See $log" }
}

function Invoke-Setup([switch]$Force) {
  Write-Log 'Checking prerequisites' 'STEP'
  Assert-Command 'dotnet' 'Install the .NET 10 SDK: https://dotnet.microsoft.com/download' | Out-Null
  $sdks = (& dotnet --list-sdks) -join "`n"
  if ($sdks -notmatch '(?m)^10\.') { Fail '.NET SDK 10.x is required (dotnet --list-sdks shows none).' }
  Assert-Command 'node' 'Install Node.js 22 LTS (22.12+): https://nodejs.org' | Out-Null
  $nodeVer = (& node --version).TrimStart('v')
  if ([version]$nodeVer -lt [version]'20.19.0') { Fail "Node.js $nodeVer is too old for Angular 21 (need 20.19+ or 22.12+)." }
  Assert-Command 'npm' 'npm ships with Node.js.' | Out-Null
  $py = Get-Command 'py' -ErrorAction SilentlyContinue
  if (-not $py -and -not (Test-Path $VenvPy)) { $py = Assert-Command 'python' 'Install Python 3.11+: https://www.python.org' }
  $sqlLocalDb = Get-Command 'sqllocaldb' -ErrorAction SilentlyContinue
  if ($sqlLocalDb -and $UseLocalData) {
    # "create -s" starts the instance, and does nothing to one that is already there.
    Invoke-Native { & sqllocaldb create $DbInstance -s 2>&1 | Out-Null }
    Invoke-Native { & sqllocaldb start $DbInstance 2>&1 | Out-Null }
  } elseif (-not $sqlLocalDb) {
    Write-Log 'sqllocaldb not found - the API needs SQL Server LocalDB or a connection string override (ConnectionStrings__KycDatabase).' 'WARN'
  }
  Write-Log ("dotnet {0} | node {1} | LocalDB {2}" -f (& dotnet --version), $nodeVer, ($(if ($sqlLocalDb) { 'ok' } else { 'missing' }))) 'OK'

  $setupLog = Join-Path $LogDir 'setup.log'
  if ($Force -or -not (Test-Path $VenvPy)) {
    Invoke-Checked 'Creating Python virtual environment (ai-engine\.venv)' {
      Push-Location $AiDir
      try { if (Get-Command py -ErrorAction SilentlyContinue) { py -3 -m venv .venv } else { python -m venv .venv } } finally { Pop-Location }
    } $setupLog
  }
  $reqStamp = Join-Path $AiDir '.venv\.requirements.stamp'
  $reqHash = (Get-FileHash (Join-Path $AiDir 'requirements.txt')).Hash
  if ($Force -or -not (Test-Path $reqStamp) -or (Get-Content $reqStamp -Raw).Trim() -ne $reqHash) {
    Invoke-Checked 'Installing Python dependencies' { & $VenvPy -m pip install --disable-pip-version-check -q -r (Join-Path $AiDir 'requirements.txt') } $setupLog
    Set-Content -Path $reqStamp -Value $reqHash -Encoding ASCII
  }
  Test-OcrModels
  if ($Force -or -not (Test-Path $NgCli)) {
    Invoke-Checked 'Installing frontend dependencies (npm install)' { Push-Location $WebDir; try { npm install --no-audit --no-fund } finally { Pop-Location } } $setupLog
  }
  Invoke-Checked 'Building the API (dotnet build)' { dotnet build (Join-Path $ApiDir 'Kyc.API.csproj') -nologo -v q -c Debug } $setupLog
  Write-Log 'Setup complete' 'OK'
}

# OCR model files ship inside the pinned rapidocr package installed above. They are checked here, never downloaded:
# the service is started with explicit model paths, so a missing file is an error, not a silent download.
function Test-OcrModels {
  $engine = if ($env:EKYC_OCR_ENGINE) { $env:EKYC_OCR_ENGINE } else { 'rapidocr' }
  if ($engine -ne 'rapidocr') { Write-Log "OCR engine '$engine' selected (EKYC_OCR_ENGINE) - model check skipped." 'WARN'; return }
  # No quotes inside the Python snippet: Windows PowerShell 5.1 does not escape embedded quotes for native programs.
  $check = 'from modules.ocr.engines import check_rapidocr_models as c; r = c(); print(len(r), sum(r.values())); raise SystemExit(0 if all(r.values()) else 3)'
  Push-Location $AiDir
  try { $out = (& $VenvPy -c $check 2>&1) -join ' '; $code = $LASTEXITCODE } finally { Pop-Location }
  if ($code -ne 0) {
    Fail ("OCR model files are missing or the OCR package is broken (expected/present: {0}). Run launcher\Setup-KYC.bat to reinstall the Python dependencies." -f $out)
  }
  Write-Log ("OCR model files present (expected/present: {0}; bundled with rapidocr, nothing downloaded)" -f $out) 'OK'
}

# start
function Start-Service2($svc) {
  $out = Join-Path $LogDir ($svc.Name + '.log')
  $err = Join-Path $LogDir ($svc.Name + '.err.log')
  switch ($svc.Name) {
    'processing' { $file = $VenvPy; $argList = @('main.py'); $cwd = $AiDir }
    'api'        { $file = 'dotnet'; $argList = @('"' + $ApiDll + '"'); $cwd = $ApiDir }
    'web'        { $file = 'node'; $argList = @('"' + $NgCli + '"', 'serve', '--port', "$WebPort", '--host', 'localhost', '--no-open', '--proxy-config', ('"' + $ProxyFile + '"')); $cwd = $WebDir }
  }
  $p = Start-Process -FilePath $file -ArgumentList $argList -WorkingDirectory $cwd -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput $out -RedirectStandardError $err
  Write-Log ("Started {0} (PID {1}) - log: {2}" -f $svc.Title, $p.Id, $out)
  return [pscustomobject]@{ name = $svc.Name; pid = $p.Id; started = $p.StartTime.ToString('o'); port = $svc.Port }
}

function Wait-Healthy($svc, $entry) {
  $deadline = (Get-Date).AddSeconds($svc.TimeoutSec)
  foreach ($url in $svc.Health) {
    while ($true) {
      if (Test-Http $url) { break }
      if (-not (Get-TrackedProcess $entry)) {
        Show-LogTail $svc
        Fail ("{0} exited before becoming healthy ({1})." -f $svc.Title, $url)
      }
      if ((Get-Date) -gt $deadline) {
        Show-LogTail $svc
        Fail ("{0} did not become healthy within {1}s ({2})." -f $svc.Title, $svc.TimeoutSec, $url)
      }
      Start-Sleep -Milliseconds 750   # poll interval only; readiness is decided by the HTTP check
    }
  }
  Write-Log ("{0} is healthy on port {1}" -f $svc.Title, $svc.Port) 'OK'
}

function Show-LogTail($svc) {
  foreach ($f in @(($svc.Name + '.err.log'), ($svc.Name + '.log'))) {
    $path = Join-Path $LogDir $f
    if ((Test-Path $path) -and (Get-Item $path).Length -gt 0) {
      Write-Host "  ---- last lines of $f ----" -ForegroundColor DarkGray
      Get-Content $path -Tail 15 | ForEach-Object { Write-Host "  $_" -ForegroundColor DarkGray }
    }
  }
}

# A needed port is busy: show who owns it and ask for another port (Enter accepts the suggestion).
# Updates the service entry and the port variables so every later step (health URLs, API/CORS/proxy wiring, browser URL) agrees.
function Set-FreePort($svc, [string]$flag) {
  $owner = Get-PortOwner $svc.Port
  Write-Log ("Port {0} needed by the {1} is already in use by {2}." -f $svc.Port, $svc.Title, $owner) 'WARN'
  $taken = @($Services | ForEach-Object { $_.Port })
  $suggest = $svc.Port + 1
  while ((Test-PortInUse $suggest) -or ($taken -contains $suggest)) { $suggest++ }
  if (-not [Environment]::UserInteractive -or [Console]::IsInputRedirected) {
    Fail ("Port {0} is in use by {1}. Start on another port, e.g.: Start-KYC.bat {2} {3}" -f $svc.Port, $owner, $flag, $suggest)
  }
  while ($true) {
    $answer = Read-Host ("  Enter another port for the {0} [{1}]" -f $svc.Title, $suggest)
    if ([string]::IsNullOrWhiteSpace($answer)) { $answer = "$suggest" }
    $n = 0
    if (-not [int]::TryParse($answer.Trim(), [ref]$n) -or $n -lt 1024 -or $n -gt 65535) { Write-Host '  Enter a number between 1024 and 65535.' -ForegroundColor Yellow; continue }
    if ($taken -contains $n -and $n -ne $svc.Port) { Write-Host '  That port is already chosen for another E-KYC service.' -ForegroundColor Yellow; continue }
    break
  }
  $svc.Port = $n
  switch ($svc.Name) {
    'processing' { $script:ProcessingPort = $n; $svc.Health = @("http://127.0.0.1:$n/health", "http://127.0.0.1:$n/api/v1/ocr/readiness") }
    'api'        { $script:ApiPort = $n;        $svc.Health = @("http://localhost:$n/health/live", "http://localhost:$n/health") }
    'web'        { $script:WebPort = $n;        $svc.Health = @("http://localhost:$n/"); $script:AppUrl = "http://localhost:$n/" }
  }
  Write-Log ("Using port {0} for the {1}" -f $n, $svc.Title) 'OK'
}

# memory cap (backend = API + Python service)
# One Windows job object holds both backend processes (and their children). JOB_OBJECT_LIMIT_JOB_MEMORY caps the combined
# committed memory: when it is reached, further allocations FAIL (the service reports an error / the request is retried by the
# task queue) instead of the machine swapping or other programs being starved. Nothing is killed by the limit itself.
# Concurrency stays async: the API task workers and the Python OCR/liveness/face-match semaphores are already bounded.
Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices;
public static class EkycJob {
  [StructLayout(LayoutKind.Sequential)] struct IO { public ulong a, b, c, d, e, f; }
  [StructLayout(LayoutKind.Sequential)] struct BASIC { public long PerProcessUserTimeLimit; public long PerJobUserTimeLimit; public uint LimitFlags; public UIntPtr MinWs; public UIntPtr MaxWs; public uint ActiveProcessLimit; public UIntPtr Affinity; public uint PriorityClass; public uint SchedulingClass; }
  [StructLayout(LayoutKind.Sequential)] struct EXT { public BASIC Basic; public IO Io; public UIntPtr ProcessMemoryLimit; public UIntPtr JobMemoryLimit; public UIntPtr PeakProcess; public UIntPtr PeakJob; }
  [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr attrs, string name);
  [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetInformationJobObject(IntPtr job, int cls, ref EXT info, int len);
  [DllImport("kernel32.dll", SetLastError = true)] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
  static IntPtr job = IntPtr.Zero;
  public static void Create(ulong bytes) {
    job = CreateJobObject(IntPtr.Zero, null);
    var e = new EXT(); e.Basic.LimitFlags = 0x200; /* JOB_OBJECT_LIMIT_JOB_MEMORY */ e.JobMemoryLimit = (UIntPtr)bytes;
    if (!SetInformationJobObject(job, 9, ref e, Marshal.SizeOf(typeof(EXT)))) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
  }
  public static bool Assign(IntPtr process) { return job != IntPtr.Zero && AssignProcessToJobObject(job, process); }
}
'@

function Add-ToMemoryJob([int]$procId) {
  $p = Get-Process -Id $procId -ErrorAction SilentlyContinue
  if ($p -and [EkycJob]::Assign($p.Handle)) { return $true }
  return $false
}

# Where the database, images and keys are, unless a connection string is already set.
function Set-DataEnvironment {
  if ($UseLocalData) {
    New-Item -ItemType Directory -Force -Path (Join-Path $DataDir 'db'), (Join-Path $DataDir 'storage') | Out-Null
    $mdf = Join-Path $DataDir "db\$DbName.mdf"
    $env:ConnectionStrings__KycDatabase = "Server=(localdb)\$DbInstance;Database=$DbName;AttachDbFilename=$mdf;Trusted_Connection=True;MultipleActiveResultSets=true;TrustServerCertificate=True"
    $env:Storage__RootPath = Join-Path $DataDir 'storage'
    $env:Storage__EncryptionKeyFile = Join-Path $DataDir 'evidence-encryption.key'
    $env:Seed__CredentialsFile = Join-Path $DataDir 'credentials.txt'
  }
}

# Runs the API's host command: no web server, no migration. It prints a new account's password once.
function Invoke-Staff {
  if (-not (Test-Path $ApiDll)) { Fail 'The API is not built yet. Run: launcher\ekyc.ps1 setup' }
  if ($UseLocalData -and -not (Test-Path (Join-Path $DataDir "db\$DbName.mdf"))) { Fail 'No local database yet. Start the application once first.' }
  if ($UseLocalData) { Invoke-Native { & sqllocaldb start $DbInstance 2>&1 | Out-Null } }
  $env:ASPNETCORE_ENVIRONMENT = 'Development'
  Set-DataEnvironment
  Push-Location $ApiDir
  try { & dotnet $ApiDll staff @StaffArgs | Where-Object { $_ -notmatch '^\{' }; $script:StaffExit = $LASTEXITCODE }
  finally { Pop-Location }
}

function Invoke-Start {
  Write-Host ''
  Write-Host '  E-KYC Platform (Phase 2 - local OCR; face match, liveness and fraud checks are mock) - starting' -ForegroundColor White
  Write-Log '==== start requested ===='

  # Duplicate-instance guard: if our tracked processes are alive and healthy, just reopen the browser.
  $tracked = Read-Tracked
  $alive = @($tracked | Where-Object { Get-TrackedProcess $_ })
  if ($alive.Count -gt 0) {
    if ($alive.Count -eq $Services.Count -and (Test-Http $AppUrl)) {
      Write-Log 'E-KYC is already running (started by this launcher).' 'OK'
      if (-not $NoBrowser) { Start-Process $AppUrl }
      return
    }
    Write-Log 'A previous launch is partially running - stopping it first.' 'WARN'
    $tracked | ForEach-Object { Stop-Tracked $_ }
    Save-Tracked @()
  } elseif ($tracked.Count -gt 0) {
    Save-Tracked @()   # stale pid file
  }

  foreach ($svc in $Services) {
    while (Test-PortInUse $svc.Port) {
      $flag = @{ processing = '-ProcessingPort'; api = '-ApiPort'; web = '-WebPort' }[$svc.Name]
      Set-FreePort $svc $flag
    }
  }

  Invoke-Setup

  $env:ASPNETCORE_ENVIRONMENT = 'Development'
  $env:ASPNETCORE_URLS = "http://localhost:$ApiPort"
  # Wire the chosen ports together (environment variables override appsettings.json; nothing on disk is changed).
  $env:EKYC_AI_PORT = "$ProcessingPort"
  $env:Processing__BaseUrl = "http://127.0.0.1:$ProcessingPort/"
  # Decision D11: the API authenticates to the processing service with a key both read from EKYC_SERVICE_KEY. It is created
  # once and kept in .local, so that a service restarted on its own still matches the one left running.
  $serviceKeyFile = Join-Path $LocalDir 'processing-service.key'
  if (-not (Test-Path $serviceKeyFile)) {
    New-Item -ItemType Directory -Force -Path $LocalDir | Out-Null
    $bytes = New-Object byte[] 32
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    [System.IO.File]::WriteAllText($serviceKeyFile, [Convert]::ToBase64String($bytes))
  }
  $env:EKYC_SERVICE_KEY = ([System.IO.File]::ReadAllText($serviceKeyFile)).Trim()
  $env:Cors__AllowedOrigins__0 = "http://localhost:$WebPort"
  Set-DataEnvironment
  # Dev-server proxy for /api, /health and /swagger -> the API port (the committed proxy.conf.json is left untouched).
  $proxy = [ordered]@{}
  foreach ($p in '/api', '/health', '/swagger') { $proxy[$p] = [ordered]@{ target = "http://localhost:$ApiPort"; secure = $false; changeOrigin = $false; logLevel = 'warn' } }
  [System.IO.File]::WriteAllText($ProxyFile, ($proxy | ConvertTo-Json -Depth 4))
  [System.IO.File]::WriteAllText($PortsFile, (@{ WebPort = $WebPort; ApiPort = $ApiPort; ProcessingPort = $ProcessingPort } | ConvertTo-Json))
  $env:PYTHONUNBUFFERED = '1'
  $env:NG_CLI_ANALYTICS = 'false'

  $started = @()
  [EkycJob]::Create([uint64]$MemoryLimitGB * 1GB)
  $env:DOTNET_GCHeapHardLimit = ("0x{0:X}" -f ([uint64]([math]::Max(1, [math]::Floor($MemoryLimitGB * 0.4))) * 1GB))   # managed heap of the API: at most 40% of the cap
  Write-Log ("Backend memory cap: {0} GB combined (API + Python); API managed heap capped at {1:N0} GB" -f $MemoryLimitGB, [math]::Max(1, [math]::Floor($MemoryLimitGB * 0.4))) 'INFO'
  foreach ($svc in $Services) {
    Write-Log ("Starting {0}" -f $svc.Title) 'STEP'
    $entry = Start-Service2 $svc
    $started += $entry
    if ($svc.Name -ne 'web') { [void](Add-ToMemoryJob $entry.pid) }   # the Angular dev server is not part of the backend cap
    try {
      Save-Tracked $started; Wait-Healthy $svc $entry
      if ($svc.Name -ne 'web') {   # the venv python.exe starts the real interpreter as a child: put the port owner in the job too
        $owner = Get-NetTCPConnection -LocalPort $svc.Port -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($owner -and $owner.OwningProcess -ne $entry.pid) { [void](Add-ToMemoryJob $owner.OwningProcess) }
      }
    }
    catch { $started | ForEach-Object { Stop-Tracked $_ }; Save-Tracked @(); throw }
  }

  Write-Host ''
  Write-Log "E-KYC is running: $AppUrl" 'OK'
  Write-Host ("    API + Swagger : http://localhost:{0}/swagger" -f $ApiPort) -ForegroundColor Gray
  Write-Host ("    Processing    : http://127.0.0.1:{0}/health" -f $ProcessingPort) -ForegroundColor Gray
  Write-Host ("    Logs          : {0}" -f $LogDir) -ForegroundColor Gray
  $cred = if ($UseLocalData) { Join-Path $DataDir 'credentials.txt' } else { Join-Path $LocalDir 'dev-credentials.txt' }
  if (Test-Path $cred) { Write-Host ("    Admin login   : see {0} (generated, development only)" -f $cred) -ForegroundColor Gray }
  Write-Host  '    Stop with     : launcher\Stop-KYC.bat' -ForegroundColor Gray
  Write-Host ''
  if (-not $NoBrowser) { Start-Process $AppUrl }
}

function Invoke-Stop {
  Write-Log '==== stop requested ===='
  $tracked = Read-Tracked
  if ($tracked.Count -eq 0) { Write-Log 'Nothing to stop - no processes were started by this launcher.' 'OK'; return }
  # Stop in reverse start order: web, api, processing.
  [array]::Reverse($tracked)
  $tracked | ForEach-Object { Stop-Tracked $_ }
  Save-Tracked @()
  Write-Log 'E-KYC stopped.' 'OK'
}

function Invoke-Status {
  $tracked = Read-Tracked
  if ($tracked.Count -eq 0) { Write-Host '  No processes tracked by the launcher.' }
  foreach ($e in $tracked) {
    $state = if (Get-TrackedProcess $e) { 'running' } else { 'not running' }
    Write-Host ("  {0,-11} PID {1,-7} port {2}  {3}" -f $e.name, $e.pid, $e.port, $state)
  }
  foreach ($svc in $Services) {
    $ok = Test-Http $svc.Health[-1]
    Write-Host ("  {0,-27} {1}" -f $svc.Title, $(if ($ok) { 'healthy' } else { 'unavailable' })) -ForegroundColor $(if ($ok) { 'Green' } else { 'DarkGray' })
  }
}

try {
  switch ($Command) {
    'start'  { Invoke-Start }
    'stop'   { Invoke-Stop }
    'status' { Invoke-Status }
    'setup'  { Invoke-Setup -Force }
    'staff'  { Invoke-Staff; if ($StaffExit) { exit $StaffExit } }
  }
} catch {
  Write-Log $_.Exception.Message 'ERROR'
  Write-Host ("  Launcher log: {0}" -f $LauncherLog) -ForegroundColor DarkGray
  exit 1
}
