param(
    [string]$Version = "1.0.0",
    [string]$Runtime = "win-x64",
    [switch]$FrameworkDependent,
    [switch]$All
)

$ErrorActionPreference = "Stop"

if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') {
    throw "Invalid Version format: '$Version'. Expected semantic version like 1.0.0."
}
if ($Runtime -notin @("win-x64")) {
    throw "Unsupported Runtime: '$Runtime'. This project targets x64; allowed value: win-x64."
}
if ($All -and $FrameworkDependent) {
    throw "Cannot combine -All with -FrameworkDependent. Use -All to publish both lightweight and portable packages."
}

$repoRoot = [System.IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
$appProj = Join-Path $repoRoot "src\LocalSendShelf.App\LocalSendShelf.App.csproj"
$outRoot = [System.IO.Path]::GetFullPath((Join-Path $repoRoot "publish"))
$outPrefix = $outRoot.TrimEnd('\', '/') + '\'
$sumPath = Join-Path $outRoot "SHA256SUMS.txt"
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)

New-Item -ItemType Directory -Force -Path $outRoot | Out-Null

Write-Host "Restoring LocalSend Shelf v$Version ($Runtime)..." -ForegroundColor Cyan
dotnet restore $appProj -r $Runtime --disable-parallel
if ($LASTEXITCODE -ne 0) {
    throw "dotnet restore failed with exit code $LASTEXITCODE"
}

function Write-VersionChecksums {
    param(
        [string]$NewSumLine,
        [string]$ZipName
    )

    $versionPrefixPattern = "^[0-9a-f]{64}\s+LocalSendShelf-v$([regex]::Escape($Version))-"
    $sameZipPattern = "\s+$([regex]::Escape($ZipName))$"

    $currentVersionLines = @()
    if (Test-Path -LiteralPath $sumPath) {
        $rawLines = [System.IO.File]::ReadAllLines($sumPath, [System.Text.Encoding]::UTF8)
        $currentVersionLines = @(
            $rawLines |
            ForEach-Object { $_.TrimStart([char]0xFEFF).Trim() } |
            Where-Object {
                $_ -and
                ($_ -match $versionPrefixPattern) -and
                ($_ -notmatch $sameZipPattern)
            }
        )
    }

    $currentVersionLines += $NewSumLine
    $ordered = @($currentVersionLines | Sort-Object)
    [System.IO.File]::WriteAllLines($sumPath, $ordered, $utf8NoBom)
}

function Publish-Package {
    param(
        [bool]$IsLightweight
    )

    $flavor = if ($IsLightweight) { "lightweight" } else { "portable" }
    $selfContainedArg = if ($IsLightweight) { "false" } else { "true" }
    $packageName = "LocalSendShelf-v$Version-$Runtime-$flavor"
    $stageDir = [System.IO.Path]::GetFullPath((Join-Path $outRoot $packageName))
    $zipPath = [System.IO.Path]::GetFullPath((Join-Path $outRoot "$packageName.zip"))

    if (-not $stageDir.StartsWith($outPrefix, [System.StringComparison]::OrdinalIgnoreCase) -or
        -not $zipPath.StartsWith($outPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Resolved output path escaped publish root."
    }

    if (Test-Path -LiteralPath $stageDir) { Remove-Item -LiteralPath $stageDir -Recurse -Force }
    if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }

    Write-Host "Publishing Single-File LocalSend Shelf v$Version ($Runtime, flavor=$flavor, self-contained=$selfContainedArg)..." -ForegroundColor Cyan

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
    if (-not $IsLightweight) {
        $publishArgs += "-p:EnableCompressionInSingleFile=true"
    }
    & dotnet @publishArgs

    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish ($flavor) failed with exit code $LASTEXITCODE"
    }

    Write-Host "Creating ZIP archive: $zipPath" -ForegroundColor Cyan
    Compress-Archive -LiteralPath (Get-ChildItem -LiteralPath $stageDir | Select-Object -ExpandProperty FullName) -DestinationPath $zipPath -CompressionLevel Optimal

    $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $zipPath).Hash.ToLowerInvariant()
    $zipName = Split-Path -Leaf $zipPath
    $sumLine = "$hash  $zipName"
    Write-VersionChecksums -NewSumLine $sumLine -ZipName $zipName

    $zipSizeMb = [math]::Round((Get-Item -LiteralPath $zipPath).Length / 1MB, 2)
    Write-Host "Done! Package: $zipPath ($zipSizeMb MB)" -ForegroundColor Green
    Write-Host "SHA-256: $sumLine" -ForegroundColor Green
}

if ($All) {
    # Reset checksum manifest cleanly for a fresh full version build
    if (Test-Path -LiteralPath $sumPath) { Remove-Item -LiteralPath $sumPath -Force }
    Publish-Package -IsLightweight $true
    Publish-Package -IsLightweight $false
}
else {
    Publish-Package -IsLightweight ([bool]$FrameworkDependent)
}
