# Security Policy & Architecture

## Security Architecture Summary

LocalDrive is designed with defense-in-depth protections for cloud credentials and user data on Windows:

1. **Legitimate Browser OAuth 2.0 Only**
   - LocalDrive never asks users to enter their Google, Microsoft, Dropbox, or Box passwords inside the application. All interactive OAuth flows run in the user's default system browser with loopback verification.
2. **Windows DPAPI & Credential Manager Vault**
   - Sensitive secrets (OAuth client secrets, Rclone configuration master keys) are encrypted using Windows Data Protection API (`ProtectedData.Protect` under `DataProtectionScope.CurrentUser` with application-specific entropy) and backed by Windows Credential Manager (`Advapi32` `CredWriteW`/`CredReadW`) plus atomic DPAPI vault files.
3. **Encrypted Rclone Configuration (`RCLONE_ENCRYPT_V0`)**
   - Cloud provider refresh tokens stored in `%LOCALAPPDATA%\LocalDrive\security\rclone.conf` are encrypted at rest by Rclone using a 256-bit random key stored exclusively inside the DPAPI vault.
4. **Authenticated Loopback-Only Remote Control (`127.0.0.1`)**
   - Per-mount Rclone `--rc` servers bind strictly to `127.0.0.1:<ephemeral-port>` with per-session cryptographically generated Basic-Auth usernames and passwords. Unauthenticated requests receive `401 Unauthorized`.
5. **Command-Injection Prevention**
   - External processes (`rclone.exe`, `msiexec.exe`) are launched via `ProcessStartInfo.ArgumentList` without `cmd.exe` or shell string concatenation.
6. **Automatic Log Redaction**
   - `SensitiveLogRedactor` strips OAuth tokens (`access_token`, `refresh_token`, `ya29.*`), Google client secrets (`GOCSPX-*`), passwords, and `Authorization` headers before writing to SQLite activity logs or diagnostic exports.
7. **Cryptographic Update Verification**
   - Application updates downloaded from GitHub Releases are verified against their published `SHA-256` digest before execution, with automatic rollback snapshots of user configuration.

## Supported Versions

| Version | Supported |
| :--- | :---: |
| `1.0.x` | ✅ Yes |

## Reporting a Vulnerability

Please **do not** open a public GitHub issue for suspected security vulnerabilities.

Instead, report security issues privately via **[GitHub Private Vulnerability Reporting](https://github.com/ngounbunlux52-sudo/LocalDrive/security/advisories/new)** on this repository. Include:
- Affected LocalDrive version and Windows version.
- Step-by-step reproduction details or proof-of-concept.
- Potential impact assessment.

We aim to acknowledge vulnerability reports within 72 hours and coordinate a fix and advisory release promptly.
