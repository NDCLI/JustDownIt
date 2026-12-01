<#
.SYNOPSIS
    Builds, tests, publishes self-contained win-x64 Release binaries (Desktop + NativeHost),
    bundles the MV3 Browser Extension and portable directory structure into a ZIP archive,
    and emits SHA256SUMS.txt under dist/.
#>
[CmdletBinding()]
param(
    [string]$Version = "1.0.0",
    [switch]$SkipTests,
    [switch]$FrameworkDependent
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $RepoRoot
try {
    Write-Host "==> 1/5 Regenerating AppIcon.ico and building JustDownIt.sln (Release)..." -ForegroundColor Cyan
    & (Join-Path $PSScriptRoot "Generate-Icon.ps1")
    dotnet build JustDownIt.sln -c Release
    if ($LASTEXITCODE -ne 0) { throw "Release build failed." }

    if (-not $SkipTests) {
        Write-Host "==> 2/5 Running automated test suite (Release)..." -ForegroundColor Cyan
        dotnet test JustDownIt.sln -c Release --no-build -v q
        if ($LASTEXITCODE -ne 0) { throw "Unit tests failed." }
    }

    $DistDir = Join-Path $RepoRoot "dist"
    $PublishDir = Join-Path $DistDir "JustDownIt-$Version-win-x64"
    if (Test-Path $PublishDir) {
        Remove-Item -Recurse -Force $PublishDir -ErrorAction Stop
    }
    New-Item -ItemType Directory -Path $PublishDir -Force | Out-Null

    $SelfContainedArg = if ($FrameworkDependent) { "false" } else { "true" }
    Write-Host "==> 3/5 Publishing win-x64 Desktop & NativeHost (self-contained=$SelfContainedArg)..." -ForegroundColor Cyan

    dotnet publish src\JustDownIt.Desktop\JustDownIt.Desktop.csproj `
        -c Release -r win-x64 --self-contained $SelfContainedArg `
        -p:PublishReadyToRun=true -p:DebugSymbols=false -p:DebugType=none `
        -o $PublishDir
    if ($LASTEXITCODE -ne 0) { throw "Desktop publish failed." }

    dotnet publish src\JustDownIt.NativeHost\JustDownIt.NativeHost.csproj `
        -c Release -r win-x64 --self-contained $SelfContainedArg `
        -p:PublishReadyToRun=true -p:DebugSymbols=false -p:DebugType=none `
        -o $PublishDir
    if ($LASTEXITCODE -ne 0) { throw "NativeHost publish failed." }

    Write-Host "==> 4/5 Bundling README, MV3 browser extension, and portable bin/ folder..." -ForegroundColor Cyan
    if (Test-Path "README.md") {
        Copy-Item "README.md" -Destination $PublishDir -Force
    }

    $ExtDest = Join-Path $PublishDir "extension"
    Copy-Item "src\JustDownIt.BrowserExtension" -Destination $ExtDest -Recurse -Force

    $BinDir = Join-Path $PublishDir "bin"
    New-Item -ItemType Directory -Path $BinDir -Force | Out-Null
    Set-Content -Path (Join-Path $BinDir "README.txt") -Value "Place optional yt-dlp.exe and ffmpeg.exe binaries in this folder for portable media extraction." -Encoding UTF8

    Write-Host "==> 5/5 Packaging portable ZIP archive and SHA256SUMS.txt..." -ForegroundColor Cyan
    $ZipPath = Join-Path $DistDir "JustDownIt-$Version-win-x64-portable.zip"
    if (Test-Path $ZipPath) { Remove-Item -Force $ZipPath }
    Compress-Archive -Path "$PublishDir\*" -DestinationPath $ZipPath -CompressionLevel Optimal

    $Hash = (Get-FileHash -Path $ZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $SumsPath = Join-Path $DistDir "SHA256SUMS.txt"
    Set-Content -Path $SumsPath -Value "$Hash  $([System.IO.Path]::GetFileName($ZipPath))" -Encoding UTF8

    Write-Host ""
    Write-Host "Release packaging complete!" -ForegroundColor Green
    Get-ChildItem -Path $DistDir -File | Select-Object Name, @{Name = "SizeMB"; Expression = { [math]::Round($_.Length / 1MB, 2) } } | Format-Table -AutoSize
}
finally {
    Pop-Location
}
