param(
    [string]$PublishDir = ""
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot

$resolvedPublishDir = if ([string]::IsNullOrWhiteSpace($PublishDir)) {
    "$repoRoot\artifacts\publish\win-x64"
} else {
    [IO.Path]::GetFullPath($PublishDir)
}

# 1. Publish Release Windows x64 build
& "$PSScriptRoot\build.ps1" -Configuration Release -SelfContained $true -PublishDir $resolvedPublishDir

# 2. Locate Inno Setup Compiler (ISCC.exe)
$isccCandidates = @(
    "$repoRoot\.tools\innosetup\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles}\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
)
$iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) {
    $cmd = Get-Command iscc -ErrorAction SilentlyContinue
    if ($cmd) { $iscc = $cmd.Source }
}
if (-not $iscc) {
    throw "Inno Setup Compiler (ISCC.exe) not found. Install Inno Setup 6+ or place in .tools\innosetup."
}

$distDir = "$repoRoot\dist"
New-Item -ItemType Directory -Force -Path $distDir | Out-Null

Write-Host "==> Compiling standalone Windows x64 installer via Inno Setup ($iscc)..." -ForegroundColor Cyan
& $iscc "/DPublishDir=$resolvedPublishDir" "$repoRoot\installer\LocalDrive.iss"
if ($LASTEXITCODE -ne 0) {
    throw "Inno Setup compilation failed with exit code $LASTEXITCODE"
}

$installerFile = Join-Path $distDir "LocalDrive-Setup-Windows-x64.exe"
if (-not (Test-Path $installerFile)) {
    throw "Expected installer output not found at $installerFile"
}

$publishDir = $resolvedPublishDir
$portableZip = Join-Path $distDir "LocalDrive-Portable-Windows-x64.zip"
if (Test-Path $portableZip) {
    Remove-Item $portableZip -Force
}
Write-Host "==> Packaging standalone portable archive: $portableZip..." -ForegroundColor Cyan
Compress-Archive -Path "$publishDir\*" -DestinationPath $portableZip -CompressionLevel Optimal

$installerHash = (Get-FileHash -Path $installerFile -Algorithm SHA256).Hash.ToLowerInvariant()
$portableHash  = (Get-FileHash -Path $portableZip -Algorithm SHA256).Hash.ToLowerInvariant()

$sumLines = @(
    "$installerHash  LocalDrive-Setup-Windows-x64.exe",
    "$portableHash  LocalDrive-Portable-Windows-x64.zip"
)
$sumLines | Set-Content -Path (Join-Path $distDir "SHA256SUMS.txt") -Encoding ASCII
$sumLines | Set-Content -Path (Join-Path $distDir "SHA256SUMS") -Encoding ASCII

$sizeMb = [math]::Round((Get-Item $installerFile).Length / 1MB, 2)
$zipMb  = [math]::Round((Get-Item $portableZip).Length / 1MB, 2)
Write-Host "==> Successfully created installer: $installerFile ($sizeMb MB)" -ForegroundColor Green
Write-Host "==> Installer SHA-256: $installerHash" -ForegroundColor Green
Write-Host "==> Successfully created portable archive: $portableZip ($zipMb MB)" -ForegroundColor Green
Write-Host "==> Portable SHA-256:  $portableHash" -ForegroundColor Green
