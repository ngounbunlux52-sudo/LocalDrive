using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using LocalDrive.Core.Interfaces;
using LocalDrive.Infrastructure.Persistence;

namespace LocalDrive.Infrastructure.Security;

/// <summary>
/// Protects sensitive secrets using Windows DPAPI (CurrentUser scope + application entropy)
/// backed by Windows Credential Manager (Advapi32 CredWriteW/CredReadW) and an encrypted DPAPI vault
/// for secrets exceeding Win32 CRED_MAX_CREDENTIAL_BLOB_SIZE (2560 bytes).
/// </summary>
public sealed class WindowsCredentialStore : ISecretStore
{
    private const uint CRED_TYPE_GENERIC = 1;
    private const uint CRED_PERSIST_LOCAL_MACHINE = 2;
    private const int MaxCredManagerBlobBytes = 2048;

    private static readonly byte[] ApplicationEntropy =
        Encoding.UTF8.GetBytes("LocalDrive.Windows.VirtualDrive.SecretStore.v1");

    private readonly string _vaultDirectory;
    private readonly string _credentialPrefix;

    public WindowsCredentialStore(AppPaths paths, string credentialPrefix = "LocalDrive/")
    {
        _vaultDirectory = paths.VaultDirectory;
        _credentialPrefix = credentialPrefix;
        Directory.CreateDirectory(_vaultDirectory);
    }

    public void SaveSecret(string key, string plaintextSecret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(plaintextSecret);

        var plainBytes = Encoding.UTF8.GetBytes(plaintextSecret);
        byte[] protectedBytes;
        try
        {
            protectedBytes = ProtectedData.Protect(plainBytes, ApplicationEntropy, DataProtectionScope.CurrentUser);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }

        // Always persist DPAPI-encrypted file in local user vault for crash resilience and large OAuth tokens
        Directory.CreateDirectory(_vaultDirectory);
        var vaultFile = GetVaultFilePath(key);
        var tempFile = vaultFile + ".tmp";
        try
        {
            File.WriteAllBytes(tempFile, protectedBytes);
            File.Move(tempFile, vaultFile, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempFile)) File.Delete(tempFile);
            }
            catch
            {
                // Ignore best-effort temp cleanup
            }
        }

        // Also store in Windows Credential Manager when within Win32 blob limit
        if (protectedBytes.Length <= MaxCredManagerBlobBytes)
        {
            if (!TryWriteWindowsCredential(GetTargetName(key), protectedBytes))
            {
                // Ensure stale Windows Credential Manager blob cannot mask newer vault value
                TryDeleteWindowsCredential(GetTargetName(key));
            }
        }
        else
        {
            // Remove stale smaller entry so vault is authoritative
            TryDeleteWindowsCredential(GetTargetName(key));
        }
    }

    public string? GetSecret(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        // Prefer authoritative DPAPI vault file first (always updated atomically), fall back to Windows Credential Manager
        var vaultFile = GetVaultFilePath(key);
        if (File.Exists(vaultFile))
        {
            var decryptedVault = TryUnprotect(File.ReadAllBytes(vaultFile));
            if (decryptedVault is not null)
            {
                return decryptedVault;
            }
        }

        var credBytes = TryReadWindowsCredential(GetTargetName(key));
        if (credBytes is not null)
        {
            return TryUnprotect(credBytes);
        }

        return null;
    }

    private static string? TryUnprotect(byte[] protectedBytes)
    {
        try
        {
            var plainBytes = ProtectedData.Unprotect(protectedBytes, ApplicationEntropy, DataProtectionScope.CurrentUser);
            try
            {
                return Encoding.UTF8.GetString(plainBytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainBytes);
            }
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    public void DeleteSecret(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        TryDeleteWindowsCredential(GetTargetName(key));
        var vaultFile = GetVaultFilePath(key);
        if (File.Exists(vaultFile))
        {
            File.Delete(vaultFile);
        }
    }

    public bool HasSecret(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }
        if (File.Exists(GetVaultFilePath(key)))
        {
            return true;
        }
        return TryReadWindowsCredential(GetTargetName(key)) is not null;
    }

    private string GetTargetName(string key) => $"{_credentialPrefix}{key}";

    private string GetVaultFilePath(string key)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
        return Path.Combine(_vaultDirectory, $"{hash}.dpapi");
    }

    private static bool TryWriteWindowsCredential(string targetName, byte[] blob)
    {
        IntPtr blobPtr = IntPtr.Zero;
        try
        {
            blobPtr = Marshal.AllocHGlobal(blob.Length);
            Marshal.Copy(blob, 0, blobPtr, blob.Length);

            var cred = new NativeCredential
            {
                Flags = 0,
                Type = CRED_TYPE_GENERIC,
                TargetName = targetName,
                Comment = "Protected by LocalDrive DPAPI Secret Store",
                CredentialBlobSize = (uint)blob.Length,
                CredentialBlob = blobPtr,
                Persist = CRED_PERSIST_LOCAL_MACHINE,
                AttributeCount = 0,
                Attributes = IntPtr.Zero,
                TargetAlias = null,
                UserName = Environment.UserName
            };

            return CredWriteW(ref cred, 0);
        }
        catch
        {
            // DPAPI vault file remains authoritative if Windows Credential Manager service is unavailable
            return false;
        }
        finally
        {
            if (blobPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(blobPtr);
            }
        }
    }

    private static byte[]? TryReadWindowsCredential(string targetName)
    {
        if (!CredReadW(targetName, CRED_TYPE_GENERIC, 0, out var credPtr) || credPtr == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var cred = Marshal.PtrToStructure<NativeCredential>(credPtr);
            if (cred.CredentialBlob == IntPtr.Zero || cred.CredentialBlobSize == 0)
            {
                return null;
            }
            var buffer = new byte[cred.CredentialBlobSize];
            Marshal.Copy(cred.CredentialBlob, buffer, 0, buffer.Length);
            return buffer;
        }
        catch
        {
            return null;
        }
        finally
        {
            CredFree(credPtr);
        }
    }

    private static void TryDeleteWindowsCredential(string targetName)
    {
        try
        {
            CredDeleteW(targetName, CRED_TYPE_GENERIC, 0);
        }
        catch
        {
            // Ignore if absent
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("Advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWriteW([In] ref NativeCredential userCredential, [In] uint flags);

    [DllImport("Advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredReadW(string target, uint type, int reservedFlag, out IntPtr credentialPtr);

    [DllImport("Advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDeleteW(string target, uint type, int flags);

    [DllImport("Advapi32.dll", EntryPoint = "CredFree", SetLastError = true)]
    private static extern void CredFree([In] IntPtr cred);
}
