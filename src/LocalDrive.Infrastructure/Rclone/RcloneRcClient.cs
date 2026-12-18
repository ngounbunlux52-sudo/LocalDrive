using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LocalDrive.Core.Interfaces;
using LocalDrive.Core.Models;

namespace LocalDrive.Infrastructure.Rclone;

/// <summary>
/// Communicates exclusively with authenticated localhost (127.0.0.1) Rclone Remote Control (RC) endpoints.
/// </summary>
public sealed class RcloneRcClient : IRcloneRcClient
{
    private readonly HttpClient _httpClient;

    public RcloneRcClient(HttpClient? httpClient = null)
    {
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
    }

    public async Task<RcCoreStats?> GetCoreStatsAsync(int port, string username, string password, CancellationToken ct = default)
    {
        using var doc = await PostRcAsync(port, username, password, "core/stats", "{}", ct);
        if (doc is null) return null;

        var root = doc.RootElement;
        long bytes = root.TryGetProperty("bytes", out var bp) && bp.TryGetInt64(out var bv) ? bv : 0L;
        double speed = root.TryGetProperty("speed", out var sp) && sp.TryGetDouble(out var sv) ? sv : 0.0;
        int transfers = root.TryGetProperty("transfers", out var tp) && tp.TryGetInt32(out var tv) ? tv : 0;
        int errors = root.TryGetProperty("errors", out var ep) && ep.TryGetInt32(out var ev) ? ev : 0;
        int transferringLen = 0;
        if (root.TryGetProperty("transferring", out var trArr) && trArr.ValueKind == JsonValueKind.Array)
        {
            transferringLen = trArr.GetArrayLength();
        }

        return new RcCoreStats(bytes, speed, Math.Max(transferringLen, 0), errors);
    }

    public async Task<RcVfsStats?> GetVfsStatsAsync(int port, string username, string password, CancellationToken ct = default)
    {
        using var doc = await PostRcAsync(port, username, password, "vfs/stats", "{}", ct);
        if (doc is null) return null;

        var root = doc.RootElement;
        int inUse = root.TryGetProperty("inUse", out var iu) && iu.TryGetInt32(out var iuv) ? iuv : 0;

        if (!root.TryGetProperty("diskCache", out var dc) || dc.ValueKind != JsonValueKind.Object)
        {
            return new RcVfsStats(0, 0, 0, 0, inUse, 0, false);
        }

        long bytesUsed = dc.TryGetProperty("bytesUsed", out var bu) && bu.TryGetInt64(out var buv) ? buv : 0L;
        int files = dc.TryGetProperty("files", out var fl) && fl.TryGetInt32(out var flv) ? flv : 0;
        int upInProg = dc.TryGetProperty("uploadsInProgress", out var uip) && uip.TryGetInt32(out var uipv) ? uipv : 0;
        int upQueued = dc.TryGetProperty("uploadsQueued", out var uq) && uq.TryGetInt32(out var uqv) ? uqv : 0;
        int errored = dc.TryGetProperty("erroredFiles", out var ef) && ef.TryGetInt32(out var efv) ? efv : 0;
        bool oos = dc.TryGetProperty("outOfSpace", out var os) && os.ValueKind == JsonValueKind.True;

        return new RcVfsStats(bytesUsed, files, upInProg, upQueued, inUse, errored, oos);
    }

    public async Task<IReadOnlyList<PendingVfsUploadItem>> GetVfsUploadQueueAsync(int port, string username, string password, CancellationToken ct = default)
    {
        using var doc = await PostRcAsync(port, username, password, "vfs/queue", "{}", ct);
        if (doc is null) return Array.Empty<PendingVfsUploadItem>();

        if (!doc.RootElement.TryGetProperty("queue", out var qArr) || qArr.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<PendingVfsUploadItem>();
        }

        var items = new List<PendingVfsUploadItem>();
        foreach (var el in qArr.EnumerateArray())
        {
            int id = el.TryGetProperty("id", out var idp) && idp.TryGetInt32(out var idv) ? idv : 0;
            string name = el.TryGetProperty("name", out var np) ? (np.GetString() ?? string.Empty) : string.Empty;
            long size = el.TryGetProperty("size", out var szp) && szp.TryGetInt64(out var szv) ? szv : 0L;
            bool uploading = el.TryGetProperty("uploading", out var up) && up.ValueKind == JsonValueKind.True;
            int tries = el.TryGetProperty("tries", out var trp) && trp.TryGetInt32(out var trv) ? trv : 0;
            double expiry = el.TryGetProperty("expiry", out var exp) && exp.TryGetDouble(out var exv) ? exv : 0.0;
            items.Add(new PendingVfsUploadItem(id, name, size, uploading, tries, expiry));
        }
        return items;
    }

    public async Task ExpediteVfsQueueUploadsAsync(int port, string username, string password, CancellationToken ct = default)
    {
        var queue = await GetVfsUploadQueueAsync(port, username, password, ct);
        foreach (var item in queue)
        {
            if (!item.IsUploading)
            {
                var payload = JsonSerializer.Serialize(new
                {
                    id = item.Id,
                    expiry = -1000.0,
                    relative = false
                });
                using var _ = await PostRcAsync(port, username, password, "vfs/queue-set-expiry", payload, ct);
            }
        }
    }

    public async Task SetBandwidthLimitAsync(int port, string username, string password, int kbps, CancellationToken ct = default)
    {
        var rate = kbps > 0 ? $"{kbps}k" : "off";
        var payload = JsonSerializer.Serialize(new { rate });
        using var _ = await PostRcAsync(port, username, password, "core/bwlimit", payload, ct);
    }

    public async Task<bool> RequestCleanQuitAsync(int port, string username, string password, CancellationToken ct = default)
    {
        try
        {
            using var req = CreateAuthenticatedRequest(port, username, password, "core/quit", "{}");
            using var resp = await _httpClient.SendAsync(req, ct);
            return resp.IsSuccessStatusCode;
        }
        catch (HttpRequestException)
        {
            // Rclone often closes the TCP socket immediately upon accepting /core/quit
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task<JsonDocument?> PostRcAsync(int port, string username, string password, string endpoint, string jsonBody, CancellationToken ct)
    {
        try
        {
            using var req = CreateAuthenticatedRequest(port, username, password, endpoint, jsonBody);
            using var resp = await _httpClient.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }
            var stream = await resp.Content.ReadAsStreamAsync(ct);
            return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        }
        catch
        {
            return null;
        }
    }

    private static HttpRequestMessage CreateAuthenticatedRequest(int port, string username, string password, string endpoint, string jsonBody)
    {
        // Strictly bind to 127.0.0.1 loopback
        var uri = new Uri($"http://127.0.0.1:{port}/{endpoint.TrimStart('/')}");
        var req = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
        };
        var token = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{username}:{password}"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", token);
        return req;
    }
}
