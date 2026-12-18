$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot

$dotnetExe = if (Test-Path "$repoRoot\.tools\dotnet\dotnet.exe") {
    "$repoRoot\.tools\dotnet\dotnet.exe"
} else {
    "dotnet"
}

Write-Host "==> Running LocalDrive Automated Test Suite (Unit + Security + Real Windows WinFsp Filesystem Integration)..." -ForegroundColor Cyan
& $dotnetExe test "$repoRoot\tests\LocalDrive.Tests\LocalDrive.Tests.csproj" -c Release --logger "console;verbosity=normal"
if ($LASTEXITCODE -ne 0) {
    throw "Automated test suite failed with exit code $LASTEXITCODE"
}
Write-Host "==> All automated tests passed!" -ForegroundColor Green
