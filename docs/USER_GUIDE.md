# LocalDrive User Guide

## 1. Connecting Cloud Storage Accounts (Google Drive, OneDrive, Dropbox, Box)

1. Open **Add Account** in the left navigation sidebar.
2. Select your cloud provider:
   - **Google Drive** (Personal Gmail or Google Workspace)
   - **Microsoft OneDrive Personal**
   - **Microsoft OneDrive Business / SharePoint**
   - **Dropbox**, **Box**, **pCloud**, **S3 Compatible**, **Nextcloud / WebDAV**, **SFTP**, or **Extensible Rclone Provider**
3. Enter a friendly **Account Display Name** (e.g., `Personal Google Drive` or `Work OneDrive`). You can connect as many accounts from the same provider as you like.
4. *(Recommended)* Keep **"Test first connection using a dedicated '/LocalDrive-Test' sandbox folder"** checked for your first connection so you can test mounting safely before switching the root folder to `/` (your full cloud drive).
5. **Google Drive only — one-time Google OAuth setup** (section *Google OAuth Setup* on the same page):
   1. **Configure OAuth Audience** → the app must be **External** (Publishing status *Testing* is fine). Add every Gmail address you want to connect under **Test users**. An *Internal* audience only allows accounts of the owner's Workspace organization (Google shows `403 org_internal`).
   2. **Enable Google Drive API**.
   3. **Create Desktop OAuth Client** → *Create client* → Application type **Desktop app** → *Create* → **Download JSON**.
   4. **Import Credentials JSON** → choose the downloaded `client_secret_….json`. LocalDrive stores it encrypted with Windows DPAPI and immediately runs **Validate Credentials** (checks the Client ID/Secret pair with Google; it cannot check Audience/Test users — Google checks those when you sign in).
   - Nothing is ever imported automatically. Use **Reset Saved Credentials** (with confirmation) to remove them; already-connected accounts keep working.
6. Click **Connect Google Drive** (or **Sign In via Browser** for other providers). Your default browser opens Google's **account picker** — choose the Gmail account to connect and click *Continue*. For a different browser/profile, use **Copy Sign-In Link Instead**. Repeat with another account name to connect more Gmail accounts; each gets its own drive letter.
   - The sign-in waits up to 5 minutes; **Cancel Sign-In** stops it and you can retry immediately.
   - If Google shows an error page, expand **Google showed an error in the browser?** for the matching fix.

---

## 2. Mounting Virtual Local Drives in Windows File Explorer

1. Open **My Cloud Drives**.
2. Review your account card:
   - **Drive Letter**: Choose any unused Windows drive letter (e.g., `G:`, `H:`, `I:`, `J:`). LocalDrive automatically filters out physical disks and conflicting mounts.
   - **Drive Display Name**: Customize the volume label shown in Windows File Explorer under **This PC**.
   - **Cloud Root Folder**: Leave blank for the full account root (`/`), or enter a subfolder path (e.g., `Projects/2026`).
   - **Access Mode**:
     - New drives default to **Read-Only (Safe Testing)** so accidental edits or deletions are impossible while testing.
     - Click the access mode button to switch to **Read-Write Enabled**. LocalDrive will ask for explicit confirmation because deleting a file on a writable cloud drive in Windows File Explorer also deletes the remote cloud file.
   - **Presentation Mode**: Leave unchecked to mount as a standard local disk under *This PC*, or check **Present as Network Drive** (`--network-mode`) if preferred by specific enterprise software.
3. Click **Save Drive Settings**, then click **Mount Drive**.
4. Click **Open in Explorer** (or open Windows File Explorer → **This PC**) to use your cloud storage just like a local Windows drive!

---

## 3. On-Demand Streaming vs. Managed Offline Copies

- **On-Demand Streaming**: When you browse a 2 TB Google Drive or OneDrive on a laptop with 25 GB of free SSD space, LocalDrive downloads only folder metadata. File contents stream on demand when you open a file.
- **Keeping Specific Files Offline**:
  1. Open **File Manager** in LocalDrive.
  2. Select any file and click **Keep Offline (Pin)**.
  3. LocalDrive downloads a managed local offline copy (marked with a green **Pinned Offline** badge) and lets you sync or unpin offline copies anytime in **Cache Management**.

---

## 4. Managing the Local VFS Cache

Open **Cache Management** to:
- View **Current VFS Cache**, **Evictable Clean Cache**, **Protected Pending Uploads**, and **Managed Offline Copies**.
- Relocate the cache directory to any local physical SSD or HDD (LocalDrive prevents placing the cache inside its own virtual drives).
- Pick a **Cache Size Target** (`1 GB`, `2 GB`, `5 GB`, `10 GB`, `20 GB`, or custom GB) and **Minimum Physical Free Space Protection** (default `10 GB`).
  - *Note*: Cache size targets act as automatic eviction targets rather than hard caps because currently open files and dirty files waiting to upload are protected until upload completes.
- Run **Safe Manual Cache Cleanup** at any time—clean unused chunks are evicted while dirty/pending uploads are strictly preserved.

---

## 5. Cloud File Manager, Transfer Manager & Backup Manager

- **File Manager**: Drag and drop files from Windows directly onto the file grid to queue uploads, search recursively, create folders, rename, inspect checksums, or perform **Verified Moves** between two different cloud accounts (LocalDrive copies first, verifies destination integrity, and removes the original only after verification passes).
- **Transfer Manager**: Track real-time upload/download speeds, byte progress, and ETA; pause, resume, retry, or cancel transfers; and adjust concurrency (`1–16`) or bandwidth limits (`KB/s`) live.
- **Backup & Restore**: Schedule non-destructive `Local -> Cloud` or `Cloud -> External Hard Drive` backups (`ManualOnly`, `Hourly`, `Every6Hours`, `Daily`, `Weekly`) with automatic post-copy integrity verification and one-click non-destructive restore.

---

## 6. System Tray & Windows Startup

- Right-click the **LocalDrive** dark-orange cloud-drive icon in the Windows system tray to:
  - View live upload and download speeds (`↑` / `↓`).
  - **Mount All Configured Drives** or **Unmount All Drives Safely**.
  - Jump straight to any mounted virtual drive in Windows File Explorer.
  - **Pause / Resume Cloud Transfers**.
  - **Exit LocalDrive** (LocalDrive automatically checks for pending cloud uploads before shutting down).
