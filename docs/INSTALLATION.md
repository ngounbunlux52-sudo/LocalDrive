# LocalDrive Installation Guide

## System Requirements

- **Operating System**: Windows 10 (version 1809 / build 17763 or later) or Windows 11
- **Architecture**: Windows x64 (64-bit)
- **Local Disk Space**: ~200 MB for application binaries + configurable VFS streaming cache target (default 2 GB target, customizable on any physical SSD or HDD)
- **Existing Cloud Apps**: LocalDrive operates independently and never removes or modifies existing Google Drive or Microsoft OneDrive desktop applications.

---

## Option 1: One-Click Standalone Windows Installer (Recommended)

1. Run **`LocalDrive-Setup-Windows-x64.exe`**.
2. Review the MIT License and Third-Party Open-Source Notices (Rclone & WinFsp).
3. Choose optional shortcuts (Desktop icon, Launch LocalDrive automatically on Windows startup) and click **Install**.
   - The installer includes the self-contained Windows x64 `.NET` desktop runtime and the SHA-256 verified official `rclone.exe` binary, so **no separate .NET runtime download is needed** on a clean Windows PC.
4. Launch **LocalDrive** at the end of setup.

### First-Launch Dependency Setup Wizard

On first launch, LocalDrive automatically performs its environment check:
1. Detects your Windows CPU architecture (`X64`).
2. Verifies the bundled or managed **Rclone** engine.
3. Checks whether the **WinFsp** virtual filesystem driver is installed and active.
4. If WinFsp is missing on a clean Windows machine, click **Install & Verify Dependencies**:
   - LocalDrive downloads the official signed WinFsp `.msi` package from `github.com/winfsp/winfsp/releases/latest`, verifies its Authenticode digital signature, and prompts for Windows Administrator (UAC) approval solely for installing the WinFsp MSI driver.
   - Windows Defender and Windows security features are never weakened or disabled.
5. Once verified, click **Continue to Cloud Account Wizard →** to connect your Google Drive or OneDrive account.

---

## Option 2: Portable / Build Output Execution

After running `.\scripts\build.ps1`, you can also launch the standalone published executable directly from:

```text
artifacts\publish\win-x64\LocalDrive.exe
```

---

## Upgrading & Uninstalling

- **User Data Location**: All encrypted account configurations, DPAPI secret blobs, settings, drive letter assignments, VFS cache files, and SQLite transfer history are stored in `%LOCALAPPDATA%\LocalDrive`.
- **Upgrades**: Installing a newer `LocalDrive-Setup-Windows-x64.exe` over an existing version automatically preserves all connected cloud accounts, OAuth tokens, drive letters, cache preferences, and recoverable transfer queues.
- **Uninstalling**: Uninstalling LocalDrive via *Windows Settings → Installed Apps* cleanly removes the LocalDrive program files and startup registry entry without deleting any files in your cloud storage accounts.
