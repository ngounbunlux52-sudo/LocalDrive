# LocalDrive Troubleshooting Guide

All diagnostic events—with sensitive tokens and passwords automatically redacted—can be viewed and exported in **Activity and Logs**.

---

## Common Issues & Recovery Steps

### 1. Rclone or WinFsp Missing on First Launch
- **Symptom**: Dependency banner reports *Rclone Cloud Engine Missing* or *WinFsp Virtual Filesystem Driver Missing*.
- **Solution**: Open **Settings → Open Dependency Setup Wizard** and click **Install & Verify Dependencies**. Approve the Windows UAC prompt when Windows Installer (`msiexec`) installs the official signed WinFsp MSI package. If you just upgraded an older WinFsp installation, Windows may require a one-time reboot before mounting new drives.

### 2. Google Drive Sign-In Errors

LocalDrive connects Google Drive only with **your own** Google Cloud OAuth client (type **Desktop app**). It never silently falls back to rclone's shared client. Setup and status live in **Add Account → Google Drive → Google OAuth Setup**.

Some errors are shown by Google **only in the browser** and are never sent back to LocalDrive. In that case LocalDrive keeps waiting (up to 5 minutes, or until you click **Cancel Sign-In**) and cannot tell which error you saw — match the code on the browser page:

| Browser shows | Cause | Fix |
|---|---|---|
| `403 org_internal` — "*App* can only be used within its organisation" | OAuth **Audience = Internal** (Workspace-only) | **Configure OAuth Audience** → **Make external** (status *Testing*) → add each Gmail under **Test users**. Requires project owner rights; a Workspace admin policy may block it. Otherwise create a new project with **No organization** (signed in with a personal Gmail) and a new Desktop client there. |
| `403 access_denied` — "has not completed the Google verification process" | Audience is External/Testing but this Gmail is not a test user | **Configure OAuth Audience** → **Test users** → **Add users** → Save |
| `403 rate_limit_exceeded` | Google is throttling new sign-ins for that OAuth client (typical for rclone's shared client) | Import your own Desktop client JSON, or wait |
| `400 redirect_uri_mismatch` | Web-type client without `http://127.0.0.1:53682/` | Create a **Desktop app** client (loopback allowed automatically) |

Errors LocalDrive **does** receive and reports precisely:
- **`invalid_client`** — the Client ID was not found or the Client Secret is wrong (a common mistake is pasting the Client ID into the secret field). Click **Import Credentials JSON**, then **Validate Credentials**.
- **`invalid_grant`** — the authorization was revoked/expired. Testing-mode apps get refresh tokens that expire after 7 days; publish the app *In production* to avoid weekly re-sign-in. Use **Reauthenticate OAuth** in My Cloud Drives.
- **`access_denied`** returned to LocalDrive — you clicked Cancel on Google's consent screen.
- **Sign-In Port 53682 Is Busy** — another sign-in (LocalDrive or another rclone-based app) is waiting. LocalDrive stops its own stale helpers automatically; close the other app's sign-in otherwise.

**Wrong browser opened?** Click **Copy Sign-In Link Instead** (or **Copy Sign-In Link** in the orange box) and paste it into the browser where the account is signed in. The link always shows Google's account picker, so you can connect several Gmail accounts one after another.

### 3. Drive Letter Unavailable or Already in Use
- **Symptom**: Mounting fails with *Drive Letter Already In Use*.
- **Solution**: Windows physical partitions, USB drives, mapped SMB shares, or `subst` drives already occupy that letter. Select another unused letter (such as `M:`, `N:`, `O:`, or `P:`) from the **Drive Letter** dropdown in **My Cloud Drives**.

### 4. "Permission Denied" When Saving or Deleting on a Mounted Drive
- **Symptom**: Windows File Explorer reports write-protection or permission denied when creating or editing files.
- **Solution**: New LocalDrive mounts default to **Read-Only (Safe Testing)** mode. Unmount the drive in **My Cloud Drives**, click **Read-Only (Safe Testing)** to review and confirm **Read-Write** mode, save, and mount again.

### 5. Cloud Provider API Rate Limits (`429 Too Many Requests`)
- **Symptom**: Transfers slow down or log *Cloud Provider Rate Limit Reached*.
- **Solution**:
  1. LocalDrive automatically applies exponential backoff and retries transient `429` responses.
  2. In **Settings**, lower **Concurrent Transfers** (e.g., from `4` to `2`) and **API TPS Limit** (e.g., to `4` req/sec).
  3. For heavy Google Drive or OneDrive usage, configure your own **Custom OAuth Client ID & Secret** when adding the account so you aren't sharing a global OAuth client quota.

### 6. Low Physical Disk Space Warning
- **Symptom**: Dashboard or Cache Management displays a yellow or red *Low Physical Disk Space* alert.
- **Solution**:
  1. Open **Cache Management** and click **Safe Manual Cache Cleanup** to evict clean temporary cached chunks immediately.
  2. If your `C:` drive is small, use **Quick-Select Available Physical Disk** in Cache Management to relocate the VFS cache to a larger secondary SSD/HDD (e.g., `D:\` or `F:\`).

### 7. Cannot Unmount Because Files Are Open or Uploads Are Pending
- **Symptom**: Unmounting warns *Pending Cloud Uploads Still In Progress* or *Files Are Open on Virtual Drive*.
- **Solution**:
  - Wait for pending uploads to finish flushing to your cloud account so all edits reach the remote server safely.
  - Close any applications (Word, Excel, PDF readers, media players, or PowerShell/Explorer windows) holding open handles on that drive letter, then click **Unmount Safely** again.

### 8. Unsupported Windows Filenames
- **Symptom**: Uploading or renaming warns about invalid Windows filename characters (`< > : " / \ | ? *`), trailing periods/spaces, or reserved device names (`CON`, `PRN`, `AUX`, `NUL`, `COM1`–`COM9`, `LPT1`–`LPT9`).
- **Solution**: Use the sanitized filename suggestion shown in the LocalDrive error notification. Rclone automatically encodes special characters on cloud remotes when mounted via WinFsp.

### 9. Cloud Storage Quota Full
- **Symptom**: Uploads fail with *Cloud Storage Quota Full* (`507 Insufficient Storage` / `storageQuotaExceeded`).
- **Solution**: Check **Storage Analytics** to view your account's used vs. total cloud allowance. Empty your cloud provider's remote Trash/Recycle Bin in your web browser or free up remote cloud space—pending VFS uploads remain safely preserved in your local protected dirty cache until remote quota is available.
