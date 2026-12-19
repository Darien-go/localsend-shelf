param(
    [string]$Version = "0.2.0",
    [string]$Runtime = "win-x64",
    [switch]$FrameworkDependent
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$appProj = Join-Path $repoRoot "src\LocalSendShelf.App\LocalSendShelf.App.csproj"
$outRoot = Join-Path $repoRoot "publish"
$flavor = if ($FrameworkDependent) { "framework-dependent" } else { "portable" }
$stageDir = Join-Path $outRoot "LocalSendShelf-v$Version-$Runtime-$flavor"
$zipPath = "$stageDir.zip"

if (Test-Path $stageDir) { Remove-Item $stageDir -Recurse -Force }
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
New-Item -ItemType Directory -Force -Path $outRoot | Out-Null

$selfContainedArg = if ($FrameworkDependent) { "false" } else { "true" }
Write-Host "Restoring LocalSend Shelf v$Version ($Runtime)..." -ForegroundColor Cyan

dotnet restore $appProj -r $Runtime --disable-parallel
if ($LASTEXITCODE -ne 0) {
    throw "dotnet restore failed with exit code $LASTEXITCODE"
}

Write-Host "Publishing LocalSend Shelf v$Version ($Runtime, self-contained=$selfContainedArg)..." -ForegroundColor Cyan

dotnet publish $appProj `
    -c Release `
    -r $Runtime `
    --no-restore `
    --self-contained $selfContainedArg `
    -p:Version=$Version `
    -p:DebugSymbols=false `
    -p:DebugType=none `
    -o $stageDir

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

Write-Host "Creating ZIP archive: $zipPath" -ForegroundColor Cyan
Compress-Archive -Path (Join-Path $stageDir "*") -DestinationPath $zipPath -CompressionLevel Optimal

$hash = (Get-FileHash -Algorithm SHA256 -Path $zipPath).Hash.ToLowerInvariant()
$zipName = Split-Path -Leaf $zipPath
$sumLine = "$hash  $zipName"
$sumPath = Join-Path $outRoot "SHA256SUMS.txt"
Set-Content -Path $sumPath -Value $sumLine -Encoding UTF8

$zipSizeMb = [math]::Round((Get-Item $zipPath).Length / 1MB, 2)
Write-Host "Done! Package: $zipPath ($zipSizeMb MB)" -ForegroundColor Green
Write-Host "SHA-256: $sumLine" -ForegroundColor Green
