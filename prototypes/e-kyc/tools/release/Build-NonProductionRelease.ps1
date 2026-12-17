<#
 Builds the NON-PRODUCTION release package from the working tree. Refuses to overwrite an existing release.
 Output: <repo>\release\<Version>\  (package folder, zip, SHA256SUMS.txt). Uses no network and installs nothing.
#>
param([string]$Version = '1.0.0-nonprod.rc1')
$ErrorActionPreference = 'Stop'
$Repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$Out = Join-Path $Repo "release\$Version"
if (Test-Path $Out) { throw "Release $Version already exists at $Out. Choose a new version; nothing is overwritten." }
$Pkg = Join-Path $Out "E-KYC-NonProduction-$Version"
New-Item -ItemType Directory -Force -Path $Pkg | Out-Null
$stamp = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')

# 1. Backend, Release, version stamped into the assembly at publish time only.
& dotnet publish (Join-Path $Repo 'backend\Kyc.API\Kyc.API.csproj') -c Release -o (Join-Path $Pkg 'app') -nologo -v q "-p:Version=$Version" "-p:InformationalVersion=$Version" "-p:DebugType=none"
if ($LASTEXITCODE) { throw 'dotnet publish failed' }
Remove-Item (Join-Path $Pkg 'app\appsettings.Development.json') -ErrorAction SilentlyContinue
Copy-Item (Join-Path $PSScriptRoot 'package-template\config\appsettings.NonProduction.json') (Join-Path $Pkg 'app\')
# The packaged appsettings.json must not point at the development database, storage or key folders of a source checkout.
$pk = Join-Path $Pkg 'app\appsettings.json'
$t = [IO.File]::ReadAllText($pk)
$t = $t.Replace('Database=EKyc;', 'Database=EKycNonProd;').Replace('(localdb)\\MSSQLLocalDB', '(localdb)\\EKycNonProd').Replace('../../storage', '../data/storage').Replace('../../.local/', '../data/keys/')
if ($t -match 'Database=EKyc;|\.\./\.\./') { throw 'packaged appsettings.json still refers to a source-checkout resource' }
[IO.File]::WriteAllText($pk, $t)

# 2. Frontend production build.
Push-Location (Join-Path $Repo 'frontend\angular-app'); try { & npx ng build --configuration production | Out-Null; if ($LASTEXITCODE) { throw 'ng build failed' } } finally { Pop-Location }
New-Item -ItemType Directory -Force -Path (Join-Path $Pkg 'web') | Out-Null
Copy-Item (Join-Path $Repo 'frontend\angular-app\dist\angular-app\browser') (Join-Path $Pkg 'web\site') -Recurse
Copy-Item (Join-Path $PSScriptRoot 'package-template\web\serve.mjs') (Join-Path $Pkg 'web\')

# 3. Processing service source only: no tests, datasets, scripts, caches or virtual environment.
$ai = Join-Path $Pkg 'ai-engine'; New-Item -ItemType Directory -Force -Path $ai | Out-Null
foreach ($d in 'app', 'modules', 'catalogue', 'models') { Copy-Item (Join-Path $Repo "ai-engine\$d") (Join-Path $ai $d) -Recurse }
Copy-Item (Join-Path $Repo 'ai-engine\main.py') $ai
New-Item -ItemType Directory -Force -Path (Join-Path $Pkg 'shared') | Out-Null   # the OCR field registry is read from <package>\shared
Copy-Item (Join-Path $Repo 'shared\ocr-registry') (Join-Path $Pkg 'shared\ocr-registry') -Recurse
Get-ChildItem $ai -Recurse -Directory -Force | Where-Object { $_.Name -in '__pycache__', 'tests', 'datasets', 'evaluation', 'fixtures' } | Sort-Object { $_.FullName.Length } -Descending | ForEach-Object { if (Test-Path $_.FullName) { Remove-Item $_.FullName -Recurse -Force } }
Copy-Item (Join-Path $PSScriptRoot 'package-template\requirements-runtime.txt') $ai

# 4. Scripts, release documents, version file.
Copy-Item (Join-Path $PSScriptRoot 'package-template\scripts') (Join-Path $Pkg 'scripts') -Recurse
Copy-Item (Join-Path $PSScriptRoot 'package-template\config') (Join-Path $Pkg 'config') -Recurse
$docs = Join-Path $Pkg 'docs'; New-Item -ItemType Directory -Force -Path $docs | Out-Null
if (Test-Path (Join-Path $Repo 'docs\release')) { Get-ChildItem (Join-Path $Repo 'docs\release') -Filter 'NON_PRODUCTION_*.md' | Copy-Item -Destination $docs }
@{ product = 'E-KYC'; version = $Version; channel = 'NON-PRODUCTION'; builtUtc = $stamp; liveRoutingApproved = $false } | ConvertTo-Json | Set-Content (Join-Path $Pkg 'VERSION.json')

# 5. Zip and checksums (SHA-256) over every file.
$sums = Get-ChildItem $Pkg -Recurse -File | Sort-Object FullName | ForEach-Object { '{0}  {1}' -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower(), $_.FullName.Substring($Pkg.Length + 1).Replace('\', '/') }
$sums | Set-Content (Join-Path $Out 'SHA256SUMS-files.txt')
$zip = Join-Path $Out "E-KYC-NonProduction-$Version.zip"
Add-Type -AssemblyName System.IO.Compression.FileSystem
for ($i = 0; ; $i++) {   # a virus scanner can hold a fresh file briefly: retry
  try { [IO.Compression.ZipFile]::CreateFromDirectory($Pkg, $zip, [IO.Compression.CompressionLevel]::Optimal, $true); break }
  catch { if ($i -ge 5) { throw }; Remove-Item $zip -ErrorAction SilentlyContinue; Start-Sleep -Seconds 3 }
}
('{0}  {1}' -f (Get-FileHash $zip -Algorithm SHA256).Hash.ToLower(), (Split-Path $zip -Leaf)) | Set-Content (Join-Path $Out 'SHA256SUMS.txt')
Write-Host "Built $zip"
