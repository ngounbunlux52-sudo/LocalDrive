<div align="center">

<img src="src/LocalDrive.App/Assets/LocalDrive.png" alt="LocalDrive Logo" width="112" height="112" />

# LocalDrive

**Mount Google Drive, Microsoft OneDrive, Dropbox, Box, S3, and 70+ Cloud Providers as Real Virtual Local Disks in Windows File Explorer**

[![Latest Release](https://img.shields.io/github/v/release/ngounbunlux52-sudo/LocalDrive?color=C2410C&label=Release&logo=github)](https://github.com/ngounbunlux52-sudo/LocalDrive/releases/latest)
[![CI Build & Tests](https://github.com/ngounbunlux52-sudo/LocalDrive/actions/workflows/ci.yml/badge.svg)](https://github.com/ngounbunlux52-sudo/LocalDrive/actions/workflows/ci.yml)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%7C%2011%20(x64)-0078D4?logo=windows)](https://github.com/ngounbunlux52-sudo/LocalDrive/releases/latest)
[![.NET](https://img.shields.io/badge/.NET-10.0%20LTS%20%E2%80%A2%20WPF-512BD4?logo=dotnet)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/License-MIT-16A34A.svg)](LICENSE)

[Download Installer](https://github.com/ngounbunlux52-sudo/LocalDrive/releases/latest) •
[Installation Guide](docs/INSTALLATION.md) •
[User Guide](docs/USER_GUIDE.md) •
[Troubleshooting](docs/TROUBLESHOOTING.md) •
[Security Architecture](SECURITY.md)

</div>

---

## Overview

**LocalDrive** is a native Windows 10 & Windows 11 desktop application built with **C# (.NET 10 LTS)** and **WPF (MVVM)** that mounts multiple cloud storage accounts simultaneously as real Windows drive letters (`G:`, `H:`, `I:`, `L:`, etc.) under **This PC** inside **Windows File Explorer**.

Powered by the battle-tested open-source [**Rclone**](https://github.com/rclone/rclone) cloud engine and [**WinFsp**](https://github.com/winfsp/winfsp) virtual filesystem proxy, LocalDrive delivers **true on-demand VFS streaming**—letting you browse terabytes of cloud files even when your physical SSD has limited free space, downloading byte ranges only when files are actually accessed.

---

## Download

| Package | Architecture | Description |
| :--- | :---: | :--- |
| **[`LocalDrive-Setup-Windows-x64.exe`](https://github.com/ngounbunlux52-sudo/LocalDrive/releases/latest)** | Windows x64 | **Recommended.** Self-contained 1-click installer (bundles `.NET 10` runtime + verified `rclone.exe`, guides WinFsp driver setup). |
| **[`LocalDrive-Portable-Windows-x64.zip`](https://github.com/ngounbunlux52-sudo/LocalDrive/releases/latest)** | Windows x64 | Standalone portable archive—extract anywhere and run `LocalDrive.exe`. |
| **[`SHA256SUMS.txt`](https://github.com/ngounbunlux52-sudo/LocalDrive/releases/latest)** | Checksums | Cryptographic SHA-256 checksums verified automatically by LocalDrive's built-in updater. |

---

## Interface Preview

| Live Telemetry Dashboard | Multi-Drive Virtual Disk Manager |
| :---: | :---: |
| ![LocalDrive Dashboard](docs/screenshots/dashboard.png) | ![My Cloud Drives](docs/screenshots/cloud-drives.png) |

| Integrated Cloud File Manager & Verified Cross-Account Transfers |
| :---: |
| ![Cloud File Manager](docs/screenshots/file-manager.png) |

---

## Key Features

### 1. True On-Demand Cloud File Streaming (`--vfs-cache-mode full`)
- Browse multi-terabyte cloud accounts instantaneously without downloading full contents to your local SSD.
- Streams requested file chunks on demand and stages modifications safely in a local write-back VFS cache.
- Separate **Managed Offline Copies ("Keep Offline")** lets you pin selected files locally on disk.
- *Transparent expectation:* Virtual cloud drives depend on network latency and provider API throughput and do not claim identical raw I/O latency to a local NVMe SSD.

### 2. Multi-Account Browser OAuth 2.0 & Direct Google Drive Sign-In
- Connect unlimited personal or Workspace accounts across **Google Drive**, **Microsoft OneDrive (Personal & Business)**, **Dropbox**, **Box**, **pCloud**, **S3-compatible** (AWS S3, Cloudflare R2, Backblaze B2, Wasabi), **WebDAV/Nextcloud**, **FTP/SFTP**, and custom Rclone providers.
- **Zero password harvesting:** Authentication runs strictly in your default system web browser via OAuth 2.0 (`127.0.0.1` loopback callback).
- Built-in **Google Desktop OAuth JSON manager** with online credential validation, multi-Gmail account picker (`prompt=select_account`), and exact diagnostic classification (`403 org_internal`, `403 access_denied`, `403 rate_limit_exceeded`, `400 redirect_uri_mismatch`, `401 invalid_client`, `invalid_grant`).
- **1-Click Sign-In & Auto-Mount** directly from the Dashboard into Windows File Explorer.

### 3. Safety-First Windows Virtual Drive Mounting
- Automatic drive-letter conflict detection prevents mounting over physical disks, network shares, or existing virtual drives.
- Configurable **Read-Only Safe Mode** vs **Read-Write Mode** (with explicit confirmation before enabling remote-destructive Explorer deletes), custom drive display names, cloud root subfolders, network-drive presentation, auto-mount on Windows startup, and exponential-backoff auto-reconnect.
- **Single-instance System Tray integration:** Closing the window minimizes cleanly to the Windows System Tray; re-launching the Desktop/Start Menu shortcut wakes and foregrounds the active window instantaneously.

### 4. Dirty-Upload-Protected VFS Cache Management
- Store the VFS streaming cache on **any physical SSD/HDD** (with loop-mount protection blocking cache placement inside virtual cloud drives).
- Configurable cache size targets (`1 GB`, `2 GB`, `5 GB`, `10 GB`, `20 GB`, or custom) and minimum physical free-space protection (`--vfs-cache-min-free-space`).
- **Dirty Upload Shield:** Manual and automatic cache eviction inspects Rclone `vfsMeta` sidecars (`"Dirty": true`), open file handles, and active RC upload queues so unsynced files are **never** purged.

### 5. Integrated File Manager, Crash-Recoverable Transfers & Non-Destructive Backups
- **Cloud File Manager:** Browse, search, create folders, drag-and-drop upload, download, rename, inspect hashes/properties, open directly in Windows apps, or execute **Verified Cross-Account Moves** (verifies destination integrity before removing source files).
- **SQLite Transfer Queue:** Real-time speed/ETA telemetry, pause/resume, retry, cancel, concurrency limits, and bandwidth throttling—automatically recovering incomplete jobs after crashes or restarts.
- **Backup & Restore Manager:** Scheduled and on-demand non-destructive `Local → Cloud` and `Cloud → External Drive` backups with post-copy verification.

### 6. Defense-in-Depth Security Architecture
- Native Rclone configuration encryption (`RCLONE_ENCRYPT_V0`) keyed by a 256-bit random key sealed with **Windows DPAPI (`CurrentUser`) + Windows Credential Manager**.
- Per-mount Remote Control (`--rc`) endpoints bound strictly to `127.0.0.1` loopback with per-session cryptographic Basic-Auth credentials.
- Automatic regex redaction of OAuth tokens, `GOCSPX-` client secrets, passwords, and bearer headers across all activity logs and exports.

---

## Architecture

```mermaid
flowchart LR
    UI["LocalDrive WPF UI\n(MVVM + System Tray)"]
    Core["LocalDrive.Core\n(Models, Validators, Errors)"]
    Infra["LocalDrive.Infrastructure\n(Accounts, Mounts, Cache, Transfers, Backups)"]
    Vault["Windows DPAPI +\nCredential Manager"]
    DB[("SQLite State &\nSettings JSON")]
    Rclone["Rclone Engine\n(Encrypted Config + 127.0.0.1 RC)"]
    WinFsp["WinFsp Kernel/User\nVirtual Filesystem"]
    Explorer["Windows File Explorer\n(Drives G:, H:, I:...)"]
    Cloud[("Google Drive / OneDrive /\nDropbox / Box / S3")]

    UI --> Core
    UI --> Infra
    Infra --> Core
    Infra --> Vault
    Infra --> DB
    Infra -- "ArgumentList + Basic-Auth RC" --> Rclone
    Rclone <--> WinFsp
    WinFsp <--> Explorer
    Rclone <--> Cloud
```

---

## Repository Structure

```text
LocalDrive/
├── .github/
│   ├── ISSUE_TEMPLATE/               # Structured bug report & feature request forms
│   ├── PULL_REQUEST_TEMPLATE.md      # Pull request checklist
│   └── workflows/
│       ├── ci.yml                    # Automated Windows build + xUnit + WinFsp integration CI
│       └── release.yml               # Automated tagged release builder & Inno Setup packager
├── docs/
│   ├── INSTALLATION.md               # End-user installation & upgrade guide
│   ├── USER_GUIDE.md                 # Complete walkthrough of mounts, OAuth, cache & backups
│   ├── TROUBLESHOOTING.md            # Solutions for OAuth 403/400 errors, WinFsp & mount issues
│   └── screenshots/                  # Application UI screenshots
├── installer/
│   ├── LocalDrive.iss                # Inno Setup Windows x64 installer script
│   ├── LocalDrive.ico                # Multi-resolution application icon
│   └── licenses/                     # Verbatim Rclone (MIT) & WinFsp (GPLv3 + FLOSS) licenses
├── scripts/
│   ├── generate-icons.ps1            # Generates multi-resolution LocalDrive.ico & PNG assets
│   ├── build.ps1                     # Compiles & publishes self-contained win-x64 application
│   ├── test.ps1                      # Executes unit, security & live WinFsp filesystem tests
│   └── package-installer.ps1         # Produces installer .exe, portable .zip & SHA256SUMS.txt
├── src/
│   ├── LocalDrive.Core/              # Domain models, validators, error classifier & interfaces
│   ├── LocalDrive.Infrastructure/    # DPAPI vault, SQLite, Rclone CLI/RC, Mounts, Cache, Updater
│   └── LocalDrive.App/               # WPF MVVM desktop client (White & Dark Orange theme)
└── tests/
    └── LocalDrive.Tests/             # 71 automated unit, security & WinFsp integration tests
```

---

## Building & Testing from Source

### Prerequisites
- **OS:** Windows 10 (1809+) or Windows 11 (x64)
- **SDK:** [.NET 10.0 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- **Filesystem Driver:** [WinFsp](https://winfsp.dev/rel/) (required to execute live virtual-drive mounting integration tests)
- **Installer Compiler (optional):** [Inno Setup 6+](https://jrsoftware.org/isinfo.php) (`ISCC.exe`)

### Quick Commands (PowerShell)

```powershell
# Clone the repository
git clone https://github.com/ngounbunlux52-sudo/LocalDrive.git
cd LocalDrive

# 1. Run all 71 unit, security, and live WinFsp filesystem tests
.\scripts\test.ps1

# 2. Build and publish standalone Windows x64 executable (artifacts\publish\win-x64\LocalDrive.exe)
.\scripts\build.ps1 -Configuration Release -SelfContained $true

# 3. Build Windows installer + portable ZIP + SHA256SUMS.txt in dist\
.\scripts\package-installer.ps1
```

---

## Documentation

- [Installation Guide](docs/INSTALLATION.md)
- [User Guide](docs/USER_GUIDE.md)
- [Troubleshooting Guide](docs/TROUBLESHOOTING.md)
- [Security Policy & Architecture](SECURITY.md)
- [Contributing Guidelines](CONTRIBUTING.md)
- [Changelog](CHANGELOG.md)
- [Third-Party Open-Source Notices](THIRD_PARTY_NOTICES.md)

---

## License & Acknowledgements

- **LocalDrive** is licensed under the [MIT License](LICENSE) — Copyright © 2026 **NGOUNG BUNLUX** and LocalDrive Contributors.
- Cloud storage connectivity is powered by [**Rclone**](https://github.com/rclone/rclone) (MIT License).
- Windows virtual drive integration is powered by [**WinFsp**](https://github.com/winfsp/winfsp) (GPLv3 with the FLOSS Special Exception). Full license texts are preserved in [`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md) and [`installer/licenses/`](installer/licenses/).
