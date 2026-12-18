param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    [bool]$SelfContained = $true,
    [string]$PublishDir = ""
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot

$dotnetExe = if (Test-Path "$repoRoot\.tools\dotnet\dotnet.exe") {
    "$repoRoot\.tools\dotnet\dotnet.exe"
} else {
    "dotnet"
}

Write-Host "==> Generating custom multi-resolution LocalDrive icons..." -ForegroundColor Cyan
& powershell -NoProfile -ExecutionPolicy Bypass -File "$PSScriptRoot\generate-icons.ps1"

Write-Host "==> Building LocalDrive solution ($Configuration)..." -ForegroundColor Cyan
& $dotnetExe build "$repoRoot\LocalDrive.sln" -c $Configuration -v minimal
if ($LASTEXITCODE -ne 0) { throw "Solution build failed with exit code $LASTEXITCODE" }

$publishDir = if ([string]::IsNullOrWhiteSpace($PublishDir)) {
    "$repoRoot\artifacts\publish\win-x64"
} else {
    [IO.Path]::GetFullPath($PublishDir)
}
if (Test-Path $publishDir) {
    Remove-Item -Recurse -Force $publishDir
}

$scValue = if ($SelfContained) { "true" } else { "false" }
Write-Host "==> Publishing LocalDrive Windows x64 executable (SelfContained=$scValue)..." -ForegroundColor Cyan
& $dotnetExe publish "$repoRoot\src\LocalDrive.App\LocalDrive.App.csproj" `
    -c $Configuration `
    -r win-x64 `
    --self-contained $scValue `
    -p:PublishSingleFile=false `
    -o $publishDir

if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

# Bundle verified official Rclone binary modularly in bin\rclone.exe if available in .tools\rclone
$verifiedRclone = "$repoRoot\.tools\rclone\rclone.exe"
if (Test-Path $verifiedRclone) {
    $targetBin = Join-Path $publishDir "bin"
    New-Item -ItemType Directory -Force -Path $targetBin | Out-Null
    Copy-Item $verifiedRclone (Join-Path $targetBin "rclone.exe") -Force
    Write-Host "==> Bundled verified official rclone.exe in $targetBin\rclone.exe" -ForegroundColor Green
}

Write-Host "==> Published Windows x64 executable: $publishDir\LocalDrive.exe" -ForegroundColor Green
