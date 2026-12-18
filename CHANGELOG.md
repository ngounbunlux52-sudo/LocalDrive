# Changelog

All notable changes to **LocalDrive** are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.0.5] - 2026-12-18

### Added
- **1-Click Dashboard Google Drive Sign-In & Auto-Mount:** Added direct **Sign In with Google Drive** quick-connect actions on the Dashboard that automatically assign unique account names, complete browser OAuth 2.0 sign-in, mount the virtual drive letter, and open it in Windows File Explorer.
- **Single-Instance Tray Window Activation:** Re-launching `LocalDrive.exe` from a Desktop or Start Menu shortcut while LocalDrive is minimized in the Windows System Tray now signals and foregrounds the active window immediately instead of displaying a modal warning dialog.
- **Portable ZIP & SHA-256 Checksum Packaging:** `scripts/package-installer.ps1` now produces both `LocalDrive-Setup-Windows-x64.exe` and `LocalDrive-Portable-Windows-x64.zip` alongside `SHA256SUMS.txt`.
- **GitHub Actions CI & Release Workflows:** Added automated Windows x64 build, 71-test verification suite, and tagged GitHub Release publishing workflows.

### Changed
- **Redesigned Google Sign-In Setup Card:** Streamlined the Add Account Google setup card with a live credential health pill (`✓ Ready`, `✗ Invalid`, `Not set up`), an auto-collapsing 4-step Google Cloud checklist with direct Console links, and a compact error-code reference drawer.
- **Official GitHub Releases Integration:** Configured default auto-update repository to `ngounbunlux52-sudo/LocalDrive` with automatic migration from legacy placeholder settings.

### Fixed
- **Google OAuth Error Classification & Credential Validation:** Distinct classification and actionable recovery guidance for `403 org_internal`, `403 access_denied`, `403 rate_limit_exceeded`, `400 redirect_uri_mismatch`, `401 invalid_client`, `invalid_grant`, and 4-minute browser callback timeouts, plus pre-flight Google token-endpoint validation before launching the browser.
- **Credential Isolation:** Removed silent `Downloads` folder auto-imports and shared-client fallback substitution so user-selected Desktop OAuth JSON credentials in Windows DPAPI are always authoritative.

## [1.0.0] - 2026-12-16

### Added
- Initial Windows 10/11 x64 WPF desktop release integrating **Rclone** (`--vfs-cache-mode full`, encrypted `RCLONE_ENCRYPT_V0` config, authenticated `127.0.0.1` RC API) and **WinFsp** virtual drive mounting.
- Multi-account cloud management for Google Drive, Microsoft OneDrive (Personal & Business), Dropbox, Box, pCloud, S3, WebDAV, FTP/SFTP, and custom Rclone remotes.
- Dirty-upload-protected VFS Cache Manager, Managed Offline Copies, Integrated Cloud File Manager with Verified Cross-Account Move, SQLite crash-recoverable Transfer Manager, non-destructive Backup & Restore Manager, System Tray integration, and first-launch Dependency Setup Wizard.
