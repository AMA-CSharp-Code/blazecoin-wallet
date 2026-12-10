using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Blazecoin.AtomicSwap.Rpc;

/// <summary>How to reach one node: cookie file, or user and password.</summary>
public sealed record RpcSettings(string Url, string? CookieFile = null, string? User = null, string? Password = null);

/// <summary>The node answered with an error of its own (as opposed to not answering).</summary>
public sealed class RpcException(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
}

/// <summary>
/// The transport: one JSON-RPC call to a Bitcoin-family node, and nothing else. A node error is
/// an <see cref="RpcException"/>; no answer is an <see cref="HttpRequestException"/> or a timeout.
/// </summary>
public sealed class JsonRpcConnection(HttpClient http, RpcSettings settings)
{
    private int _id;

    /// <summary>A call to the node itself.</summary>
    public Task<JsonNode?> CallAsync(string method, JsonArray parameters, CancellationToken ct) =>
        PostAsync(settings.Url, method, parameters, ct);

    /// <summary>
    /// The wallet name that means "the node's only wallet". Nodes from before named wallets
    /// (Bitcoin Core 0.14 code bases such as Dogecoin Core 1.14) have one wallet and no
    /// <c>/wallet/&lt;name&gt;</c> address: its calls go to the node's own address.
    /// </summary>
    public const string OnlyWallet = "*";

    /// <summary>A call to one of the node's wallets.</summary>
    public Task<JsonNode?> CallWalletAsync(string wallet, string method, JsonArray parameters, CancellationToken ct) =>
        wallet == OnlyWallet
            ? PostAsync(settings.Url, method, parameters, ct)
            : PostAsync($"{settings.Url.TrimEnd('/')}/wallet/{Uri.EscapeDataString(wallet)}", method, parameters, ct);

    private async Task<JsonNode?> PostAsync(string url, string method, JsonArray parameters, CancellationToken ct)
    {
        var body = new JsonObject { ["jsonrpc"] = "1.0", ["id"] = Interlocked.Increment(ref _id), ["method"] = method, ["params"] = parameters };
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(Credentials())));

        using var response = await http.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        JsonNode? answer;
        try { answer = JsonNode.Parse(text); }
        catch (JsonException) { throw new HttpRequestException($"The node answered {(int)response.StatusCode} with no JSON ({method})."); }

        if (answer?["error"] is JsonObject error)
            throw new RpcException(error["code"]?.GetValue<int>() ?? 0, (string?)error["message"] ?? "unknown error");
        return answer?["result"];
    }

    /// <summary>The cookie is read on every call: the node writes a new one each time it starts.</summary>
    private string Credentials() =>
        settings.CookieFile is not null ? File.ReadAllText(settings.CookieFile).Trim() : $"{settings.User}:{settings.Password}";
}
