using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BlazecoinWallet.Core.Services;
using BlazecoinWallet.Core.Services.Mining;
using BlazecoinWallet.Core.Services.Storage;
using BlazecoinWallet.Maui.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace BlazecoinWallet.Desktop.Tests;

/// <summary>
/// "Some process that got to the RPC port first": a plain TCP listener on an EPHEMERAL loopback
/// port (port 0 - never 55413), speaking just enough HTTP to answer JSON-RPC. It records, for each
/// request, the path, the Authorization header and the body exactly as the wallet sent them.
/// </summary>
internal sealed class LoopbackListener : IDisposable
{
    public sealed record Seen(string Path, string? Authorization, string Method, string Body);

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Seen> _seen = [];

    public int Port { get; }
    public string Url => $"http://127.0.0.1:{Port}";
    public Func<Seen, (int Status, string Body)> Answer { get; set; }
    public IReadOnlyList<Seen> Requests { get { lock (_seen) return _seen.ToList(); } }
    public IEnumerable<Seen> Of(string method) => Requests.Where(r => r.Method == method);

    public LoopbackListener(Func<Seen, (int Status, string Body)> answer)
    {
        Answer = answer;
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoopAsync);
    }

    public static (int, string) Ok(string resultJson) => (200, "{\"result\":" + resultJson + ",\"error\":null,\"id\":1}");
    public static (int, string) Err(int code, string message) =>
        (500, "{\"result\":null,\"error\":{\"code\":" + code + ",\"message\":" + JsonSerializer.Serialize(message) + "},\"id\":1}");

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                _ = Task.Run(() => ServeAsync(client));
            }
        }
        catch { /* stopping */ }
    }

    private async Task ServeAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                var stream = client.GetStream();
                var buf = new List<byte>();
                var tmp = new byte[16384];
                while (true)
                {
                    int headEnd;
                    while ((headEnd = HeaderEnd(buf)) < 0)
                    {
                        var n = await stream.ReadAsync(tmp, _cts.Token);
                        if (n == 0) return;   // a bare connect-and-close: the wallet's "is anything listening?" probe
                        buf.AddRange(tmp.AsSpan(0, n).ToArray());
                    }
                    var lines = Encoding.ASCII.GetString(buf.GetRange(0, headEnd).ToArray()).Split("\r\n");
                    var path = lines[0].Split(' ')[1];
                    string? auth = null;
                    var length = 0;
                    foreach (var line in lines.Skip(1))
                    {
                        var i = line.IndexOf(':');
                        if (i < 0) continue;
                        var key = line[..i].Trim();
                        var value = line[(i + 1)..].Trim();
                        if (key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)) auth = value;
                        if (key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) length = int.Parse(value);
                    }
                    var bodyStart = headEnd + 4;
                    while (buf.Count < bodyStart + length)
                    {
                        var n = await stream.ReadAsync(tmp, _cts.Token);
                        if (n == 0) return;
                        buf.AddRange(tmp.AsSpan(0, n).ToArray());
                    }
                    var body = Encoding.UTF8.GetString(buf.GetRange(bodyStart, length).ToArray());
                    buf.RemoveRange(0, bodyStart + length);

                    var method = "";
                    try
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.ValueKind == JsonValueKind.Object) method = doc.RootElement.GetProperty("method").GetString() ?? "";
                    }
                    catch (JsonException) { }

                    var seen = new Seen(path, auth, method, body);
                    lock (_seen) _seen.Add(seen);
                    var (status, reply) = Answer(seen);
                    var payload = Encoding.UTF8.GetBytes(reply);
                    var head = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 {status} X\r\nContent-Type: application/json\r\nContent-Length: {payload.Length}\r\n\r\n");
                    await stream.WriteAsync(head, _cts.Token);
                    await stream.WriteAsync(payload, _cts.Token);
                }
            }
        }
        catch { /* connection dropped or stopping */ }
    }

    private static int HeaderEnd(List<byte> b)
    {
        for (var i = 0; i + 3 < b.Count; i++)
            if (b[i] == 13 && b[i + 1] == 10 && b[i + 2] == 13 && b[i + 3] == 10) return i;
        return -1;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
    }
}

internal sealed class ListLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Message)> Lines { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (Lines) Lines.Add((logLevel, formatter(state, exception)));
    }
}

internal sealed class TestWalletContext(string? active) : IWalletContext
{
    public string? Active { get; private set; } = active;
    public event Action? Changed;
    public void SetActive(string? name) { Active = string.IsNullOrEmpty(name) ? null : name; Changed?.Invoke(); }
}

internal sealed class MemoryStore : IKeyValueStore
{
    public readonly Dictionary<string, string> Data = new();
    public Task<string?> GetAsync(string key) => Task.FromResult(Data.TryGetValue(key, out var v) ? v : null);
    public Task SetAsync(string key, string value) { Data[key] = value; return Task.CompletedTask; }
    public Task RemoveAsync(string key) { Data.Remove(key); return Task.CompletedTask; }
}

internal static class Addr
{
    /// <summary>A checksum-valid mainnet legacy B... address for a made-up key hash (nobody's key).</summary>
    public static string Legacy(byte seed)
    {
        var payload = new byte[21];
        payload[0] = BitcoinProtocol.MainnetPubKeyVersion;
        for (var i = 0; i < 20; i++) payload[1 + i] = (byte)(seed + i);
        return BitcoinProtocol.Base58CheckEncode(payload);
    }
}

/// <summary>
/// An in-memory node with several wallets, for the tests that are about WHICH wallet a call
/// reached. Each wallet has its own keys and its own address book. Two rules are a MODEL of the
/// daemon and are named where a test leans on them: getnewaddress files the new address under
/// purpose "receive", and setlabel files an address the wallet has no key for under "send"
/// without an error (upstream Bitcoin Core's setlabel; the fork's C++ was not read for this).
/// </summary>
internal sealed class ModelNode : HttpMessageHandler
{
    public const string Url = "http://node.invalid:1";   // never resolved: the handler answers in memory

    public sealed record Call(string Method, string Wallet, string?[] Params);

    public sealed class Wallet(byte seedBase)
    {
        private byte _next = seedBase;
        public HashSet<string> Keys { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, (string Label, string Purpose)> Book { get; } = new(StringComparer.Ordinal);
        public string Mint(string label)
        {
            var a = Addr.Legacy(_next);
            _next += 20;
            Keys.Add(a);
            Book[a] = (label, "receive");
            return a;
        }
    }

    public Dictionary<string, Wallet> OnDisk { get; } = new(StringComparer.Ordinal);
    public List<string> Loaded { get; } = [];

    /// <summary>What <c>getrpcinfo</c> gives as the node's log file; null = it answers and names
    /// none. (The model used to have no answer to getrpcinfo at all, which the wallet read as
    /// "the node did not say" until an unanswered question became a refusal, review of 2026-12-23.)</summary>
    public string? LogPath { get; set; }
    public List<Call> Calls { get; } = [];
    public IEnumerable<Call> Of(string method) { lock (Calls) return Calls.Where(c => c.Method == method).ToList(); }

    public Wallet Add(string name, byte seedBase, bool loaded)
    {
        var w = new Wallet(seedBase);
        OnDisk[name] = w;
        if (loaded) Loaded.Add(name);
        return w;
    }

    public BlazecoindRpcService Rpc(IWalletContext ctx, IWalletSwitchNotice notice)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(this, disposeHandler: false));
        var config = Substitute.For<IConfiguration>();
        config["Blazecoind:RpcUrl"].Returns(Url);
        return new BlazecoindRpcService(config, ctx, factory, notice);
    }

    private static HttpResponseMessage Ok(object? result) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new { result, error = (object?)null, id = 1 }), Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage Err(int code, string message) => new(HttpStatusCode.InternalServerError)
    {
        Content = new StringContent(JsonSerializer.Serialize(new { result = (object?)null, error = new { code, message }, id = 1 }), Encoding.UTF8, "application/json"),
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(body);
        var method = doc.RootElement.GetProperty("method").GetString() ?? "";
        var ps = doc.RootElement.GetProperty("params").EnumerateArray()
            .Select(p => p.ValueKind == JsonValueKind.String ? p.GetString() : p.GetRawText()).ToArray();
        var path = request.RequestUri!.AbsolutePath;
        var name = path.StartsWith("/wallet/") ? Uri.UnescapeDataString(path["/wallet/".Length..]) : "";
        lock (Calls) Calls.Add(new Call(method, name, ps));

        switch (method)
        {
            case "listwallets": return Ok(Loaded.ToArray());
            case "listwalletdir": return Ok(new { wallets = OnDisk.Keys.Select(k => new { name = k }).ToArray() });
            case "getblockchaininfo": return Ok(new { chain = "main", blocks = 4_300_000, headers = 4_300_000 });
            case "getnetworkinfo": return Ok(new { version = 2020100, subversion = "/Blazecoin:2.2.1/", protocolversion = 70016, connections = 8 });
            case "getrpcinfo":
                return LogPath is null
                    ? Ok(new { active_commands = Array.Empty<object>() })
                    : Ok(new { active_commands = Array.Empty<object>(), logpath = LogPath });
            case "loadwallet":
                if (!OnDisk.ContainsKey(ps[0]!)) return Err(-18, "Wallet file verification failed.");
                if (Loaded.Contains(ps[0]!)) return Err(-35, "Wallet is already loaded.");
                Loaded.Add(ps[0]!);
                return Ok(new { name = ps[0], warning = "" });
            case "unloadwallet":
                if (!Loaded.Remove(ps[0]!)) return Err(-18, "Requested wallet does not exist or is not loaded");
                return Ok(new { warning = "" });
            case "verifymessage":
                return Ok(ps[1] is { } sig && sig.EndsWith("|" + ps[0] + "|" + ps[2] + ")", StringComparison.Ordinal));
        }

        if (name.Length == 0)
        {
            if (Loaded.Count == 0) return Err(-18, "No wallet is loaded.");
            if (Loaded.Count > 1) return Err(-19, "Wallet file not specified (must request wallet RPC through /wallet/<filename> uri-path).");
            name = Loaded[0];
        }
        if (!Loaded.Contains(name)) return Err(-18, "Requested wallet does not exist or is not loaded");
        var w = OnDisk[name];

        switch (method)
        {
            case "getnewaddress": return Ok(w.Mint(ps.Length > 0 ? ps[0] ?? "" : ""));
            case "setlabel":
                // MODEL (upstream Core): mine -> "receive", not mine -> "send". No error either way.
                w.Book[ps[0]!] = (ps[1] ?? "", w.Keys.Contains(ps[0]!) ? "receive" : "send");
                return Ok(null);
            case "listlabels": return Ok(w.Book.Values.Select(v => v.Label).Distinct().ToArray());
            case "getaddressesbylabel":
                var map = w.Book.Where(kv => kv.Value.Label == ps[0]).ToDictionary(kv => kv.Key, kv => new { purpose = kv.Value.Purpose });
                return map.Count == 0 ? Err(-11, "No addresses with label " + ps[0]) : Ok(map);
            case "getaddressinfo": return Ok(new { address = ps[0], ismine = w.Keys.Contains(ps[0]!) });
            case "listdescriptors": return Ok(new { descriptors = new[] { new { desc = "pkh(xpub/0/*)#abc", active = true, @internal = false } } });
            case "getwalletinfo": return Ok(new { walletname = name });   // no unlocked_until: not encrypted
            case "signmessage": return Ok("SIG(" + name + "|" + ps[0] + "|" + ps[1] + ")");
            default: return Ok(null);
        }
    }
}
