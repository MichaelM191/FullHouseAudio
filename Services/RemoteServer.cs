using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FullHouseAudio.Services;

/// <summary>
/// A tiny HTTP server on the local network that the Full House Remote phone app talks to.
/// Every request except /api/hello must carry the pairing code (header X-Code or ?code=).
/// </summary>
public sealed class RemoteServer : IDisposable
{
    public const int FirstPort = 5280;

    public interface IHandler
    {
        string PairCode { get; }
        Task<object> GetStateAsync();
        Task<string?> RunCommandAsync(JsonElement command);
        Task<byte[]?> GetIconPngAsync(string appKey);
    }

    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    readonly IHandler _handler;
    readonly CancellationTokenSource _cts = new();
    TcpListener? _listener;

    public int Port { get; private set; }
    public string? StartError { get; private set; }
    long _lastClientTicks;
    public bool HasRecentClient => Environment.TickCount64 - Interlocked.Read(ref _lastClientTicks) < 4000 && _lastClientTicks != 0;

    public RemoteServer(IHandler handler) { _handler = handler; }

    public void Start()
    {
        for (int port = FirstPort; port < FirstPort + 10; port++)
        {
            try
            {
                // FHA_REMOTE_LOOPBACK=1 keeps the server on this PC only (used for testing).
                var bind = Environment.GetEnvironmentVariable("FHA_REMOTE_LOOPBACK") == "1" ? IPAddress.Loopback : IPAddress.Any;
                var l = new TcpListener(bind, port);
                l.Start();
                _listener = l;
                Port = port;
                _ = AcceptLoopAsync(l);
                return;
            }
            catch (SocketException) { }
        }
        StartError = "Couldn't open a network port for the phone remote.";
    }

    /// <summary>This PC's addresses on the home network (Wi-Fi first), for the phone to try.</summary>
    public static List<string> GetLanAddresses()
    {
        var result = new List<(int Rank, string Ip)>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            string desc = (ni.Description + " " + ni.Name).ToLowerInvariant();
            if (desc.Contains("virtual") || desc.Contains("vmware") || desc.Contains("vbox") || desc.Contains("hyper-v") || desc.Contains("vpn") || desc.Contains("radmin")) continue;
            var props = ni.GetIPProperties();
            if (!props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))) continue;
            foreach (var ua in props.UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                int rank = ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 0 : 1;
                result.Add((rank, ua.Address.ToString()));
            }
        }
        return result.OrderBy(r => r.Rank).Select(r => r.Ip).Distinct().ToList();
    }

    async Task AcceptLoopAsync(TcpListener listener)
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(_cts.Token); }
            catch { break; }
            _ = Task.Run(() => HandleAsync(client));
        }
    }

    async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                var stream = client.GetStream();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                var req = await ReadRequestAsync(stream, timeout.Token);
                if (req == null) return;
                var (status, contentType, body) = await RouteAsync(req);
                await WriteResponseAsync(stream, status, contentType, body, timeout.Token);
            }
            catch { }
        }
    }

    sealed record Request(string Method, string Path, Dictionary<string, string> Query, Dictionary<string, string> Headers, byte[] Body);

    static async Task<Request?> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[16384];
        int filled = 0, headerEnd = -1;
        while (headerEnd < 0)
        {
            if (filled == buffer.Length) return null;
            int n = await stream.ReadAsync(buffer.AsMemory(filled), ct);
            if (n == 0) return null;
            filled += n;
            headerEnd = IndexOf(buffer, filled, "\r\n\r\n"u8);
        }

        var headerText = Encoding.ASCII.GetString(buffer, 0, headerEnd);
        var lines = headerText.Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length < 2) return null;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            int c = line.IndexOf(':');
            if (c > 0) headers[line[..c].Trim()] = line[(c + 1)..].Trim();
        }

        string target = first[1];
        string path = target;
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int q = target.IndexOf('?');
        if (q >= 0)
        {
            path = target[..q];
            foreach (var part in target[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                if (eq > 0) query[Uri.UnescapeDataString(part[..eq])] = Uri.UnescapeDataString(part[(eq + 1)..]);
            }
        }

        int length = headers.TryGetValue("Content-Length", out var cl) && int.TryParse(cl, out var len) ? Math.Clamp(len, 0, 65536) : 0;
        var body = new byte[length];
        int already = Math.Min(filled - (headerEnd + 4), length);
        Array.Copy(buffer, headerEnd + 4, body, 0, already);
        while (already < length)
        {
            int n = await stream.ReadAsync(body.AsMemory(already), ct);
            if (n == 0) break;
            already += n;
        }
        return new Request(first[0].ToUpperInvariant(), path, query, headers, body);
    }

    static int IndexOf(byte[] data, int count, ReadOnlySpan<byte> pattern) => data.AsSpan(0, count).IndexOf(pattern);

    async Task<(int, string, byte[])> RouteAsync(Request req)
    {
        if (req.Method == "OPTIONS") return (204, "text/plain", Array.Empty<byte>());

        if (req.Path == "/api/hello")
            return Ok(new { app = "Full House Audio", version = 1, machine = Environment.MachineName });

        string? code = req.Headers.TryGetValue("X-Code", out var h) ? h : req.Query.GetValueOrDefault("code");
        if (!CodeMatches(code)) return (401, "application/json", JsonSerializer.SerializeToUtf8Bytes(new { error = "Wrong pairing code" }, Json));

        Interlocked.Exchange(ref _lastClientTicks, Environment.TickCount64);

        switch (req.Path)
        {
            case "/api/state" when req.Method == "GET":
                return Ok(await _handler.GetStateAsync());

            case "/api/command" when req.Method == "POST":
                try
                {
                    using var doc = JsonDocument.Parse(req.Body);
                    string? error = await _handler.RunCommandAsync(doc.RootElement);
                    if (error != null) return (400, "application/json", JsonSerializer.SerializeToUtf8Bytes(new { error }, Json));
                    return Ok(await _handler.GetStateAsync());
                }
                catch (JsonException) { return (400, "application/json", JsonSerializer.SerializeToUtf8Bytes(new { error = "Bad request" }, Json)); }

            case "/api/icon" when req.Method == "GET":
                var png = await _handler.GetIconPngAsync(req.Query.GetValueOrDefault("key") ?? "");
                return png == null ? (404, "text/plain", Array.Empty<byte>()) : (200, "image/png", png);
        }
        return (404, "application/json", JsonSerializer.SerializeToUtf8Bytes(new { error = "Not found" }, Json));
    }

    bool CodeMatches(string? code)
    {
        var expected = Encoding.UTF8.GetBytes(_handler.PairCode);
        var given = Encoding.UTF8.GetBytes(code ?? "");
        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(expected, given);
    }

    static (int, string, byte[]) Ok(object value) => (200, "application/json", JsonSerializer.SerializeToUtf8Bytes(value, Json));

    static async Task WriteResponseAsync(NetworkStream stream, int status, string contentType, byte[] body, CancellationToken ct)
    {
        string reason = status switch { 200 => "OK", 204 => "No Content", 400 => "Bad Request", 401 => "Unauthorized", 404 => "Not Found", _ => "Error" };
        var header =
            $"HTTP/1.1 {status} {reason}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Access-Control-Allow-Origin: *\r\n" +
            "Access-Control-Allow-Headers: Content-Type, X-Code\r\n" +
            "Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n" +
            "Cache-Control: no-store\r\n" +
            "Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), ct);
        if (body.Length > 0) await stream.WriteAsync(body, ct);
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener?.Stop(); } catch { }
    }
}
