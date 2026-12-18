# Contributing to LocalDrive

Thank you for your interest in contributing to **LocalDrive**!

## Development Environment

- **Operating System:** Windows 10 (1809+) or Windows 11 (x64)
- **SDK:** .NET 10.0 LTS SDK (`net10.0-windows`)
- **Dependencies for Integration Tests:**
  - [Rclone](https://rclone.org/downloads/) (placed in `.tools\rclone\rclone.exe` or available on `PATH`)
  - [WinFsp](https://winfsp.dev/rel/) (installed on Windows so real virtual-drive mount tests can run)
  - [Inno Setup 6+](https://jrsoftware.org/isinfo.php) (optional, for building `LocalDrive-Setup-Windows-x64.exe`)

## Architecture & Conventions

- **`src/LocalDrive.Core`** — Pure domain models, interfaces, validators (`DriveLetterValidator`, `CachePathValidator`, `OAuthHelper`, `WindowsFilenameValidator`), and `ErrorClassifier`. Must remain UI-framework-agnostic.
- **`src/LocalDrive.Infrastructure`** — Windows DPAPI & Credential Manager secret vault, SQLite persistence, Rclone CLI & loopback Basic-Auth RC client, WinFsp mount lifecycle, VFS dirty-cache inspection, transfer queue, backup scheduler, and GitHub Releases updater.
- **`src/LocalDrive.App`** — WPF MVVM views, view models, theme resources (`#FFFFFF` + `#C2410C` dark orange palette), dialogs, toast notifications, and Win32 system tray service.
- **`tests/LocalDrive.Tests`** — xUnit unit tests, security/encryption tests, OAuth regression tests, and real WinFsp virtual drive integration tests.

## Security Rules for Contributors

1. **Never commit credentials or secrets** (`client_secret*.json`, OAuth tokens, `.conf`, `.dpapi`, API keys, or personal email addresses).
2. **Never pass untrusted shell command strings** — always invoke `rclone.exe` through `ProcessStartInfo.ArgumentList`.
3. **Never delete dirty VFS cache files** — any cache cleanup change must preserve files marked `"Dirty": true` in Rclone `vfsMeta` sidecars or queued in RC uploads.
4. **Redact sensitive values** — ensure any new secret or token format is covered by `SensitiveLogRedactor` and unit-tested.

## Running Tests & Building Locally

Before opening a Pull Request, run:

```powershell
# Run the full test suite
.\scripts\test.ps1

# Verify clean Release build and self-contained publish
.\scripts\build.ps1 -Configuration Release -SelfContained $true
```

## Pull Request Process

1. Fork the repository and create a descriptive feature or bugfix branch (`feat/...` or `fix/...`).
2. Add or update unit/integration tests covering your changes.
3. Ensure `.\scripts\test.ps1` and `.\scripts\build.ps1` succeed with zero errors.
4. Open a Pull Request describing the motivation, changes, and verification steps.
