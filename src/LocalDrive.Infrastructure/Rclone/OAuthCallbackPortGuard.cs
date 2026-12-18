using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using LocalDrive.Core.Errors;
using LocalDrive.Core.Validation;

namespace LocalDrive.Infrastructure.Rclone;

/// <summary>
/// Rclone's OAuth helper always listens on 127.0.0.1:53682. This guard makes sure the port is free before a sign-in
/// starts, cleans up stale rclone helpers left behind by LocalDrive itself, and refuses to touch any other application.
/// </summary>
public static class OAuthCallbackPortGuard
{
    public const int CallbackPort = 53682;

    public sealed record PortOwner(int ProcessId, string ProcessName, string? ExecutablePath);

    public static bool IsPortFree()
    {
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, CallbackPort);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    /// <summary>
    /// Ensures the callback port is free. Terminates only rclone.exe processes that belong to a LocalDrive installation
    /// (a stale sign-in helper); any other owner results in a clear error instead.
    /// </summary>
    public static async Task EnsureAvailableAsync(string localDriveRcloneExePath, Action<string>? log, CancellationToken ct)
    {
        if (IsPortFree()) return;

        var owner = TryGetListeningOwner(CallbackPort);
        if (owner is not null && IsLocalDriveRcloneHelper(owner, localDriveRcloneExePath))
        {
            try
            {
                using var proc = Process.GetProcessById(owner.ProcessId);
                proc.Kill(entireProcessTree: true);
                await proc.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
                log?.Invoke($"Stopped a stale LocalDrive sign-in helper (rclone.exe PID {owner.ProcessId}) that was holding port {CallbackPort}.");
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Fall through to the availability check below.
            }

            for (int i = 0; i < 10 && !IsPortFree(); i++)
            {
                await Task.Delay(200, ct);
            }
            if (IsPortFree()) return;
        }

        var who = owner is null
            ? "another application"
            : $"{owner.ProcessName} (PID {owner.ProcessId}{(string.IsNullOrWhiteSpace(owner.ExecutablePath) ? string.Empty : $", {owner.ExecutablePath}")})";

        throw new LocalDriveException(
            LocalDriveErrorCode.AuthenticationAlreadyInProgress,
            "Sign-In Port 53682 Is Busy",
            $"The OAuth callback port 127.0.0.1:{CallbackPort} is being used by {who}. Another sign-in (possibly from another rclone-based app) is still waiting.",
            "Finish or cancel the other sign-in (or close that application), then click Connect again.");
    }

    public static bool IsLocalDriveRcloneHelper(PortOwner owner, string localDriveRcloneExePath)
    {
        if (!string.Equals(owner.ProcessName, "rclone", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(owner.ExecutablePath))
        {
            return false;
        }

        var ownerPath = Path.GetFullPath(owner.ExecutablePath);
        if (string.Equals(ownerPath, Path.GetFullPath(localDriveRcloneExePath), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Also recognise the bundled rclone of another LocalDrive install (e.g. "C:\Program Files\LocalDrive\bin\rclone.exe").
        var dir = Path.GetDirectoryName(ownerPath);
        while (!string.IsNullOrEmpty(dir))
        {
            if (string.Equals(Path.GetFileName(dir), "LocalDrive", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(Path.Combine(dir, "LocalDrive.exe")))
            {
                return true;
            }
            dir = Path.GetDirectoryName(dir);
        }
        return false;
    }

    public static PortOwner? TryGetListeningOwner(int port)
    {
        try
        {
            int size = 0;
            const int AF_INET = 2;
            const int TCP_TABLE_OWNER_PID_LISTENER = 3;
            GetExtendedTcpTable(IntPtr.Zero, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_LISTENER, 0);
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (GetExtendedTcpTable(buffer, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_LISTENER, 0) != 0)
                {
                    return null;
                }

                int count = Marshal.ReadInt32(buffer);
                var rowPtr = buffer + 4;
                int rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();
                for (int i = 0; i < count; i++)
                {
                    var row = Marshal.PtrToStructure<MibTcpRowOwnerPid>(rowPtr + i * rowSize);
                    int rowPort = (int)(((row.LocalPort & 0xFF) << 8) | ((row.LocalPort >> 8) & 0xFF));
                    if (rowPort == port)
                    {
                        string name = "unknown";
                        string? path = null;
                        try
                        {
                            using var p = Process.GetProcessById((int)row.OwningPid);
                            name = p.ProcessName;
                            path = p.MainModule?.FileName;
                        }
                        catch
                        {
                            // Access denied for elevated processes: report what we can.
                        }
                        return new PortOwner((int)row.OwningPid, name, path);
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            // Diagnostics only.
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcpRowOwnerPid
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
        public uint OwningPid;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int pdwSize, bool bOrder, int ulAf, int tableClass, uint reserved);
}

/// <summary>
/// Converts rclone's local "http://127.0.0.1:53682/auth?state=..." link into the real provider authorization URL
/// (so LocalDrive can show which OAuth client is used and add Google's account picker), then optionally opens it in
/// the user's default browser.
/// </summary>
public static class OAuthSignInUrlResolver
{
    private static readonly HttpClient NoRedirectClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(5)
    };

    public static async Task<string> ResolveProviderUrlAsync(string localAuthUrl, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                using var response = await NoRedirectClient.GetAsync(localAuthUrl, ct);
                var location = response.Headers.Location;
                if (location is not null)
                {
                    var absolute = location.IsAbsoluteUri ? location.AbsoluteUri : new Uri(new Uri(localAuthUrl), location).AbsoluteUri;
                    return OAuthHelper.EnsureGoogleAccountSelectionPrompt(absolute);
                }
                return localAuthUrl;
            }
            catch (HttpRequestException)
            {
                await Task.Delay(300, ct); // rclone's listener may not be ready yet
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                await Task.Delay(300, ct);
            }
        }
        return localAuthUrl;
    }

    public static void OpenInDefaultBrowser(string url)
    {
        Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
    }
}
