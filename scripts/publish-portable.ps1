param(
    [string]$Version = "0.2.0",
    [string]$Runtime = "win-x64",
    [switch]$FrameworkDependent
)

$ErrorActionPreference = "Stop"

if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') {
    throw "Invalid Version format: '$Version'. Expected semantic version like 0.2.0."
}
if ($Runtime -notin @("win-x64")) {
    throw "Unsupported Runtime: '$Runtime'. This project targets x64 (Magick.NET-Q8-x64); allowed value: win-x64."
}

$repoRoot = [System.IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
$appProj = Join-Path $repoRoot "src\LocalSendShelf.App\LocalSendShelf.App.csproj"
$outRoot = [System.IO.Path]::GetFullPath((Join-Path $repoRoot "publish"))
$flavor = if ($FrameworkDependent) { "framework-dependent" } else { "portable" }
$packageName = "LocalSendShelf-v$Version-$Runtime-$flavor"
$stageDir = [System.IO.Path]::GetFullPath((Join-Path $outRoot $packageName))
$zipPath = [System.IO.Path]::GetFullPath((Join-Path $outRoot "$packageName.zip"))

$outPrefix = $outRoot.TrimEnd('\', '/') + '\'
if (-not $stageDir.StartsWith($outPrefix, [System.StringComparison]::OrdinalIgnoreCase) -or
    -not $zipPath.StartsWith($outPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "Resolved output path escaped publish root."
}

if (Test-Path -LiteralPath $stageDir) { Remove-Item -LiteralPath $stageDir -Recurse -Force }
if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
New-Item -ItemType Directory -Force -Path $outRoot | Out-Null

$selfContainedArg = if ($FrameworkDependent) { "false" } else { "true" }
Write-Host "Restoring LocalSend Shelf v$Version ($Runtime)..." -ForegroundColor Cyan

dotnet restore $appProj -r $Runtime --disable-parallel
if ($LASTEXITCODE -ne 0) {
    throw "dotnet restore failed with exit code $LASTEXITCODE"
}

Write-Host "Publishing Single-File LocalSend Shelf v$Version ($Runtime, self-contained=$selfContainedArg)..." -ForegroundColor Cyan

# Single-File bundles all managed DLLs & .NET runtime into LocalSendShelf.exe while keeping
# Magick.Native-Q8-x64.dll separate on disk for clean LGPL-3.0 dynamic linking compliance.
$publishArgs = @(
    "publish", $appProj,
    "-c", "Release",
    "-r", $Runtime,
    "--no-restore",
    "--self-contained", $selfContainedArg,
    "-p:Version=$Version",
    "-p:PublishSingleFile=true",
    "-p:IncludeNativeLibrariesForSelfExtract=false",
    "-p:DebugSymbols=false",
    "-p:DebugType=none",
    "-o", $stageDir
)
if (-not $FrameworkDependent) {
    $publishArgs += "-p:EnableCompressionInSingleFile=true"
}
& dotnet @publishArgs

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

Write-Host "Creating ZIP archive: $zipPath" -ForegroundColor Cyan
Compress-Archive -LiteralPath (Get-ChildItem -LiteralPath $stageDir | Select-Object -ExpandProperty FullName) -DestinationPath $zipPath -CompressionLevel Optimal

$hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $zipPath).Hash.ToLowerInvariant()
$zipName = Split-Path -Leaf $zipPath
$sumLine = "$hash  $zipName"
$sumPath = Join-Path $outRoot "SHA256SUMS.txt"

$existing = @()
if (Test-Path -LiteralPath $sumPath) {
    $existing = @(Get-Content -LiteralPath $sumPath | Where-Object { $_ -and ($_ -notmatch "\s+$([regex]::Escape($zipName))$") })
}
$existing += $sumLine
Set-Content -LiteralPath $sumPath -Value $existing -Encoding UTF8

$zipSizeMb = [math]::Round((Get-Item -LiteralPath $zipPath).Length / 1MB, 2)
Write-Host "Done! Package: $zipPath ($zipSizeMb MB)" -ForegroundColor Green
Write-Host "SHA-256: $sumLine" -ForegroundColor Green
