using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace BlazecoinWallet.Desktop.Tests.FakeDaemon;

// Started by the wallet's DaemonProcessManager exactly as it starts blazecoind:
//   FakeDaemon -datadir=<dir> -txindex=1
// What it does is read from <dir>/fake-daemon.json, written by the test:
//   port          the loopback port to listen on
//   bindDelayMs   how long to wait before binding (a node takes a moment to open its RPC port)
//   onBindFail    "exit" (as blazecoind does when it cannot bind) or "stay" (alive, without RPC)
//   cookie        what to write to <dir>/.cookie once bound, and to require as HTTP Basic auth
// Every request is appended to <dir>/fake-daemon.requests.log as one JSON line.
//
// An explicit Main in a named class, not top-level statements: a file with top-level statements that
// strays into another project's sources quietly becomes that project's entry point.
internal static class FakeDaemonProgram
{
    private static async Task<int> Main(string[] args)
    {
        var dataDir = args.Select(a => a.StartsWith("-datadir=", StringComparison.Ordinal) ? a["-datadir=".Length..] : null).FirstOrDefault(a => a is not null)
            ?? throw new InvalidOperationException("-datadir= is required");
        var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(Path.Combine(dataDir, "fake-daemon.json")), new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidOperationException("fake-daemon.json is empty");

        // Never outlive the test run, whatever the test does.
        _ = Task.Delay(TimeSpan.FromMinutes(2)).ContinueWith(_ => Environment.Exit(3));

        File.WriteAllText(Path.Combine(dataDir, "fake-daemon.pid"), Environment.ProcessId.ToString());
        await Task.Delay(settings.BindDelayMs);

        var listener = new TcpListener(IPAddress.Loopback, settings.Port);
        try
        {
            listener.Start();
        }
        catch (SocketException)
        {
            File.WriteAllText(Path.Combine(dataDir, "fake-daemon.bindfailed"), "");
            if (settings.OnBindFail == "stay") await Task.Delay(Timeout.Infinite);
            return 1;
        }

        // Like the node: the cookie is written only once the RPC port is bound.
        if (settings.Cookie is not null) File.WriteAllText(Path.Combine(dataDir, ".cookie"), settings.Cookie);
        var expectedAuth = settings.Cookie is null ? null : "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes(settings.Cookie));
        var log = Path.Combine(dataDir, "fake-daemon.requests.log");
        var logLock = new object();

        while (true)
        {
            var client = await listener.AcceptTcpClientAsync();
            _ = Task.Run(() => ServeAsync(client));
        }

        async Task ServeAsync(TcpClient client)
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
                            var n = await stream.ReadAsync(tmp);
                            if (n == 0) return;
                            buf.AddRange(tmp.AsSpan(0, n).ToArray());
                        }
                        var lines = Encoding.ASCII.GetString(buf.GetRange(0, headEnd).ToArray()).Split("\r\n");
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
                            var n = await stream.ReadAsync(tmp);
                            if (n == 0) return;
                            buf.AddRange(tmp.AsSpan(0, n).ToArray());
                        }
                        var body = Encoding.UTF8.GetString(buf.GetRange(bodyStart, length).ToArray());
                        buf.RemoveRange(0, bodyStart + length);

                        var method = "";
                        try
                        {
                            using var doc = JsonDocument.Parse(body);
                            method = doc.RootElement.GetProperty("method").GetString() ?? "";
                        }
                        catch (Exception) { /* not JSON-RPC */ }

                        lock (logLock) File.AppendAllText(log, JsonSerializer.Serialize(new { method, authorization = auth, body }) + "\n");

                        var (status, reply) = expectedAuth is not null && auth != expectedAuth
                            ? (401, "")
                            : (200, "{\"result\":" + Result(method) + ",\"error\":null,\"id\":1}");
                        var payload = Encoding.UTF8.GetBytes(reply);
                        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} X\r\nContent-Type: application/json\r\nContent-Length: {payload.Length}\r\n\r\n"));
                        await stream.WriteAsync(payload);
                        await stream.FlushAsync();

                        if (status == 200 && method == "stop") Environment.Exit(0);
                    }
                }
            }
            catch (Exception) { /* connection dropped */ }
        }
    }

    static string Result(string method) => method switch
    {
        "getnetworkinfo" => "{\"version\":2020100,\"subversion\":\"/Blazecoin:2.2.1/\",\"protocolversion\":70016,\"connections\":8}",
        "getblockchaininfo" => "{\"chain\":\"main\",\"blocks\":4300000,\"headers\":4300000}",
        "listwallets" => "[\"Primary\"]",
        "stop" => "\"Blazecoin server stopping\"",
        _ => "null",
    };

    static int HeaderEnd(List<byte> b)
    {
        for (var i = 0; i + 3 < b.Count; i++)
            if (b[i] == 13 && b[i + 1] == 10 && b[i + 2] == 13 && b[i + 3] == 10) return i;
        return -1;
    }
}

internal sealed record Settings(int Port, int BindDelayMs = 0, string OnBindFail = "exit", string? Cookie = null);
