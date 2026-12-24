using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace BlazecoinWallet.Core.Services;

/// <summary>Composite of the segregated RPC interfaces (see RpcInterfaces.cs).
/// Kept for the UI pages that genuinely span chain + wallet + security calls;
/// focused consumers (sync poller, miner, wallet manager, auto-payout) depend on
/// the narrow slice they use instead. One <see cref="BlazecoindRpcService"/>
/// instance backs them all.</summary>
public interface IBlazecoindRpcService
    : INodeRpc, IChainInfoRpc, IMiningRpc, IWalletRpc, ISecurityRpc
{
    // GetNewAddressAsync intentionally appears in both IMiningRpc (payout address)
    // and IWalletRpc (receive address). Re-declaring it here with `new` picks a
    // single member for composite callers, avoiding CS0121 ambiguity — the one
    // BlazecoindRpcService implementation still satisfies every interface.
    new Task<string?> GetNewAddressAsync(string label = "");
}

/// <summary>Thrown when blazecoind returns a JSON-RPC error object. Carries the
/// numeric error code so callers can branch (e.g. -18 = no wallet loaded,
/// -28 = loading block index, -4 = wallet already loaded).</summary>
public class RpcException : Exception
{
    public int Code { get; }
    public RpcException(int code, string message) : base(message) { Code = code; }
}

/// <summary>Thrown when blazecoind refuses a request because its RPC work queue is full
/// (HTTP 503 "Work queue depth exceeded" — see the fork's httpserver.cpp). This is
/// BACK-PRESSURE, NOT AN OUTAGE: the daemon is running and usually at the chain tip, it
/// just has every RPC worker busy — typically the minutes after a restart while a large
/// wallet catches up. The reply is written BEFORE the request is enqueued to a worker, so
/// the call provably never executed and is always safe to retry.
/// <para>Derives from <see cref="HttpRequestException"/> deliberately: the best-effort call
/// sites that already degrade on transport errors (ancestry tracing, address validation,
/// fee estimation) keep catching it unchanged; only the callers that want to tell "busy"
/// from "offline" — chiefly <see cref="BlazecoindRpcService.CheckConnectionAsync"/> —
/// need to name it.</para></summary>
public class DaemonBusyException : HttpRequestException
{
    public DaemonBusyException(string? detail = null)
        : base(string.IsNullOrWhiteSpace(detail)
            ? "The daemon's RPC work queue is full."
            : $"The daemon's RPC work queue is full: {detail!.Trim()}")
    { }
}

/// <summary>Thrown when a request to the node was stopped inside the app, before anything was
/// sent, for a reason the user is to be told as it stands: <see cref="Exception.Message"/> is
/// written for the user and is complete by itself (what happened, and what to do that works).
/// <para>Derives from <see cref="HttpRequestException"/> so the call sites that treat a transport
/// failure as "no answer" keep doing so. <see cref="BlazecoindRpcService.CheckConnectionAsync"/>
/// names it, to show the message unwrapped (review of 2026-12-23: wrapped in "appears to be
/// offline ... make sure the daemon is running on the correct port, then click Retry", a
/// message that said "close the wallet and open it again" contradicted itself).</para></summary>
public class RpcNotSentException : HttpRequestException
{
    public RpcNotSentException(string message) : base(message) { }
}

public class BlazecoindRpcService : IBlazecoindRpcService, IConsoleRpc, Provenance.IAncestryRpc, Provenance.IVintageSendRpc, Quantum.IExposureRpc, Quantum.IAddressMintRpc, IBoundWalletRpc, Consolidation.IConsolidationRpc, Quantum.IPostQuantumWalletRpc, Send.ISendRpc, IMessageSigningRpc, Receive.IReceiveListRpc, Wallets.INodeLogPathRpc
{
    /// <summary>The name of the HttpClient this service asks <see cref="IHttpClientFactory"/> for.
    /// The app registers its client (with the handler that lets a request out only to the
    /// wallet's own node) under this same constant: a second spelling of the name anywhere would
    /// quietly hand this service the factory's default client, with no such handler (review of
    /// 2026-12-23).</summary>
    public const string HttpClientName = "blazecoind";

    private readonly HttpClient _httpClient;
    private readonly string _rpcUrl;
    private readonly IWalletContext _walletContext;
    private readonly ILogger<BlazecoindRpcService>? _logger;
    private readonly IWalletSwitchNotice _switchNotice;
    private readonly WalletBinding _binding;
    private int _requestId;

    /// <param name="switchNotice">Required (audit 2026-11-09): it used to default to null, and a
    /// service built without one ran every write against whatever wallet a read had just moved
    /// the app to, with no error - the hold was simply off. A tool that never shows a notice
    /// passes one that nothing dismisses, or its own.</param>
    public BlazecoindRpcService(IConfiguration configuration, IWalletContext walletContext, IHttpClientFactory httpClientFactory, IWalletSwitchNotice switchNotice, ILogger<BlazecoindRpcService>? logger = null)
    {
        _rpcUrl = configuration["Blazecoind:RpcUrl"] ?? "http://127.0.0.1:55413";
        _walletContext = walletContext;
        _logger = logger;
        _switchNotice = switchNotice ?? throw new ArgumentNullException(nameof(switchNotice));
        // The same rule the Send page, auto-payout and the Console bind their wallet through
        // (IWalletBinding) - built here from the two collaborators this class already holds; it
        // keeps no state of its own.
        _binding = new WalletBinding(walletContext, _switchNotice);

        // The "blazecoind" named client (configured in MauiProgram) owns the
        // infinite client-level timeout + basic-auth header. We still cap each
        // call with a per-request CancellationToken (30s default, longer for
        // migrate/rescan), so an infinite client timeout is intentional.
        _httpClient = httpClientFactory.CreateClient(HttpClientName);
    }

    /// <summary>Default 30s per-call. Migrations and rescans pass a longer
    /// override via the overload that accepts a timeout.</summary>
    private static readonly TimeSpan DefaultRpcTimeout = TimeSpan.FromSeconds(30);

    /// <summary>For the few reads that walk a whole wallet history in one call. A mining wallet
    /// can hold tens of thousands of transactions; one pass over them takes seconds, but well
    /// past the 30s default on a busy daemon.</summary>
    private static readonly TimeSpan HistoryReadTimeout = TimeSpan.FromMinutes(5);

    /// <summary>Back-off between retries when the daemon answers HTTP 503 (RPC work queue
    /// full). Deliberately short and few: the point is to ride out a burst without the UI
    /// flickering to the offline panel, not to hide a daemon that is genuinely saturated.
    /// Total added latency stays under a second, well inside both the 30s call timeout and
    /// the sync poller's 8s cadence, so polls can never pile up on each other.</summary>
    private static readonly int[] BusyRetryDelaysMs = { 300, 600 };

    /// <summary>Matches the case-insensitive/camelCase behaviour of the
    /// HttpClient JSON extensions so manual body parsing on the error path
    /// deserializes identically to the success path.</summary>
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    private Task<T?> CallRpcMethodAsync<T>(string method, params object[] parameters)
        => CallRpcAtAsync<T>(_rpcUrl, method, DefaultRpcTimeout, parameters);

    /// <summary>
    /// The wallet RPCs that only READ — the only ones the -18 self-heal may repeat against a
    /// different wallet. Everything else moves coins, signs, hands out an address or changes a
    /// wallet's state, and a call meant for one wallet must never run against another: a
    /// <c>sendtoaddress</c> confirmed against "Savings" used to be re-sent, unchanged, from
    /// "Primary", and reported as a normal success (bug-bounty report 2026-11-06). The same went
    /// for <c>encryptwallet</c>, <c>walletpassphrase</c>, <c>getnewaddress</c>, <c>setlabel</c>
    /// and signing. An allow-list, so a wallet RPC added later is safe until someone decides
    /// otherwise.
    /// </summary>
    public static readonly IReadOnlySet<string> HealableWalletReads = new HashSet<string>(StringComparer.Ordinal)
    {
        "getwalletinfo", "getbalance", "getbalances", "listunspent", "listtransactions",
        "gettransaction", "listlabels", "getaddressesbylabel", "getaddressinfo", "listdescriptors",
    };

    /// <summary>
    /// The wallet RPCs that may follow the active wallet while a switch the app made itself is
    /// still unacknowledged: the reads that keep the window alive, and <c>walletlock</c> — locking
    /// can lose nothing on any wallet, and refusing it left a wallet unlocked. Everything else
    /// waits for the user (<see cref="IWalletBinding.BindActiveForWrite"/>).
    /// <para>A list of its own (audit 2026-11-09). This question used to be answered from
    /// <see cref="HealableWalletReads"/>, which answers a different one — "may this call be
    /// repeated against ANOTHER wallet after -18?" — so <c>walletlock</c>, which must never be
    /// repeated elsewhere, could not be let through here, and adding a call to one list changed
    /// the other. Every healable read is also listed here: a heal is what raises the notice, and
    /// the page that healed has to keep reading.</para>
    /// </summary>
    public static readonly IReadOnlySet<string> AllowedWhileSwitchUnacknowledged = new HashSet<string>(StringComparer.Ordinal)
    {
        "getwalletinfo", "getbalance", "getbalances", "listunspent", "listtransactions",
        "gettransaction", "listlabels", "getaddressesbylabel", "getaddressinfo", "listdescriptors",
        "walletlock",
    };

    /// <summary>Routes a wallet-scoped RPC through <c>/wallet/&lt;active&gt;</c>.
    /// Core demands this once more than one wallet is loaded (error -19);
    /// when no wallet is active it falls back to the base URL, preserving the
    /// original single-wallet behaviour. If the daemon answers -18 (the active
    /// wallet is no longer loaded — e.g. the daemon restarted and an RPC-loaded
    /// wallet didn't persist) and the call is a READ (<see cref="HealableWalletReads"/>),
    /// it re-points the context at a wallet that IS loaded ("Primary" preferred) and retries
    /// once, so an already-open window heals itself instead of dead-ending every page on the
    /// error — and tells the user it did (<see cref="IWalletSwitchNotice"/>). Any other call
    /// fails with <see cref="WalletNotLoadedException"/>: nothing is retried elsewhere.</summary>
    private Task<T?> CallWalletRpcAsync<T>(string method, params object[] parameters)
        => CallWalletRpcWithTimeoutAsync<T>(method, DefaultRpcTimeout, parameters);

    /// <summary>Same wallet routing and read-only -18 self-heal as <see cref="CallWalletRpcAsync{T}"/>,
    /// with a caller-chosen timeout for whole-history reads.</summary>
    private async Task<T?> CallWalletRpcWithTimeoutAsync<T>(string method, TimeSpan timeout, params object[] parameters)
    {
        // Two separate questions (audit 2026-11-09): may this call be repeated on another wallet
        // after -18, and may it follow the active wallet while a switch is unacknowledged.
        var healable = HealableWalletReads.Contains(method);
        // Nothing but the calls on that second list follows the active wallet while the user has
        // not acknowledged that it was changed for them (bug-bounty report 2026-11-09: the Console,
        // a new address, a label, a passphrase and signing all followed the context, so in the
        // moment after a read re-pointed the app the next write ran against a wallet the user had
        // not been shown yet). Everything else takes its wallet the way the Send page does —
        // through the binding, which refuses while the notice is up.
        var wallet = AllowedWhileSwitchUnacknowledged.Contains(method)
            ? _walletContext.Active ?? string.Empty
            : _binding.BindActiveForWrite();
        try
        {
            return await CallRpcAtAsync<T>(WalletUrlFor(wallet), method, timeout, parameters);
        }
        catch (RpcException ex) when (ex.Code == -18)
        {
            if (!healable) throw new WalletNotLoadedException(wallet);
            if (!await TryReassignActiveWalletAsync(wallet)) throw;
            return await CallRpcAtAsync<T>(WalletUrl(), method, timeout, parameters);
        }
    }

    /// <summary>
    /// A wallet RPC that must execute against EXACTLY <paramref name="wallet"/> — the wallet a
    /// send was reviewed on, or an auto-payout was armed on ("" = the node's default wallet
    /// endpoint). The URL is built from that name, never from the active-wallet context, so a
    /// read that re-points the context on another thread cannot move the call; and -18 is an
    /// error, never a reason to try somewhere else.
    /// </summary>
    private async Task<T?> CallPinnedWalletRpcAsync<T>(string wallet, string method, params object[] parameters)
    {
        try
        {
            return await CallRpcAtAsync<T>(WalletUrlFor(wallet), method, DefaultRpcTimeout, parameters);
        }
        catch (RpcException ex) when (ex.Code == -18)
        {
            throw new WalletNotLoadedException(wallet);
        }
    }

    /// <summary>Recovery half of the -18 self-heal above: asks the daemon which
    /// wallets are actually loaded and, if the active one isn't among them,
    /// switches the context to "Primary" (or the first loaded wallet). Returns
    /// false when there is nothing sensible to switch to — the original -18
    /// then propagates so pages can explain the situation.</summary>
    /// <param name="failedWallet">The wallet the failed call was ADDRESSED to. A page fires several
    /// reads at once; when the first to fail has already re-pointed the context, the others
    /// must simply follow it — judged against the wallet they were sent to, not against the
    /// context as it is by the time they get here (2026-11-06: the Dashboard's second read
    /// found the context already healed, concluded "-18 wasn't about the active wallet", and
    /// dead-ended the page on the error the heal exists to prevent).</param>
    private async Task<bool> TryReassignActiveWalletAsync(string? failedWallet)
    {
        List<string> loaded;
        try
        {
            loaded = await CallRpcAtAsync<List<string>>(_rpcUrl, "listwallets", DefaultRpcTimeout) ?? new List<string>();
        }
        catch
        {
            return false;
        }

        var active = _walletContext.Active;
        // Another read got here first and already switched: retry against where it went.
        if (!string.Equals(active ?? string.Empty, failedWallet ?? string.Empty, StringComparison.Ordinal))
            return !string.IsNullOrEmpty(active) && loaded.Contains(active);
        if (!string.IsNullOrEmpty(active) && loaded.Contains(active)) return false; // -18 wasn't about the active wallet
        if (loaded.Count == 0) return false;

        var fallback = loaded.Contains("Primary") ? "Primary" : loaded[0];
        _logger?.LogWarning("Active wallet \"{Active}\" is not loaded on the daemon; switching to \"{Fallback}\".",
            active, fallback);
        // The figures on screen are about to be another wallet's — say so where the user will see
        // it. Raised BEFORE the context moves: anything that sees the new wallet then also sees
        // the notice, which is what holds writes back until the user has acknowledged it.
        _switchNotice.Record(active, fallback);
        _walletContext.SetActive(fallback);
        return true;
    }

    private string WalletUrl() => WalletUrlFor(_walletContext.Active);

    private string WalletUrlFor(string? wallet) =>
        string.IsNullOrEmpty(wallet)
            ? _rpcUrl
            : $"{_rpcUrl.TrimEnd('/')}/wallet/{Uri.EscapeDataString(wallet)}";

    private Task<T?> CallRpcAtAsync<T>(string url, string method, params object[] parameters)
        => CallRpcAtAsync<T>(url, method, DefaultRpcTimeout, parameters);

    private Task<T?> CallRpcAtAsync<T>(string url, string method, TimeSpan timeout, params object[] parameters)
        => CallRpcAtAsync<T>(url, method, timeout, CancellationToken.None, parameters);

    /// <param name="ct">The caller's own cancellation, beside the per-call timeout. Cancelling it
    /// ends the call with <see cref="OperationCanceledException"/>, not the
    /// <see cref="TimeoutException"/> a call that ran out of time ends with.</param>
    private async Task<T?> CallRpcAtAsync<T>(string url, string method, TimeSpan timeout, CancellationToken ct, object[] parameters)
    {
        ct.ThrowIfCancellationRequested();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            var request = new
            {
                jsonrpc = "1.0",
                id = Interlocked.Increment(ref _requestId),
                method,
                @params = parameters
            };
            var payload = JsonSerializer.Serialize(request);

            for (var attempt = 1; ; attempt++)
            {
                using var content = new StringContent(payload, Encoding.UTF8, "application/json");
                var response = await _httpClient.PostAsync(url, content, cts.Token);

                // Bitcoin Core returns a non-2xx status (almost always HTTP 500)
                // for *most* JSON-RPC errors — not just malformed HTTP. That
                // includes RPC_IN_WARMUP (-28) while it loads the block index and
                // "wallet already loaded" (-4), each with the normal JSON-RPC
                // error envelope in the body. Read the body once and try to parse
                // that envelope first, so real RPC errors surface as RpcException
                // (carrying the numeric code callers branch on) instead of being
                // flattened into a generic HttpRequestException.
                var rawBody = await response.Content.ReadAsStringAsync();

                RpcResponse<T>? jsonResponse = null;
                if (!string.IsNullOrWhiteSpace(rawBody))
                {
                    try
                    {
                        jsonResponse = JsonSerializer.Deserialize<RpcResponse<T>>(rawBody, JsonOpts);
                    }
                    catch (JsonException)
                    {
                        // Body isn't a JSON-RPC envelope (HTML/plain error page or
                        // empty). Fall through to the transport-error path below.
                    }
                }

                if (jsonResponse?.Error != null)
                {
                    _logger?.LogError("RPC error from {Method}: {ErrorCode} - {ErrorMessage}",
                        method, jsonResponse.Error.Code, jsonResponse.Error.Message);
                    throw new RpcException(jsonResponse.Error.Code, jsonResponse.Error.Message ?? "Unknown RPC error");
                }

                // HTTP 503 = the daemon's RPC work queue is full ("Work queue depth
                // exceeded"). It is up, just saturated — commonly for a few minutes
                // after a restart while a large wallet catches up, during which the
                // 8-second sync poll would otherwise blank every page behind the
                // offline panel. The rejection happens before the request reaches a
                // worker, so nothing ran and a retry is always safe: ride out a short
                // burst here, and only then surface a typed DaemonBusyException so the
                // caller can say "busy", never "offline".
                if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
                {
                    if (attempt <= BusyRetryDelaysMs.Length)
                    {
                        var delay = BusyRetryDelaysMs[attempt - 1];
                        _logger?.LogWarning(
                            "Daemon busy on {Method} (HTTP 503, attempt {Attempt}/{Max}) — retrying in {Delay}ms",
                            method, attempt, BusyRetryDelaysMs.Length + 1, delay);
                        await Task.Delay(delay, cts.Token);
                        continue;
                    }

                    _logger?.LogWarning("Daemon still busy on {Method} after {Attempts} attempts (HTTP 503)",
                        method, attempt);
                    throw new DaemonBusyException(rawBody);
                }

                if (!response.IsSuccessStatusCode)
                {
                    // Non-2xx with no parseable JSON-RPC error: the earliest
                    // startup window, where the HTTP server is listening but the
                    // RPC dispatcher isn't registered yet, so blazecoind replies
                    // HTTP 500 with an empty body. Surface as a transport error —
                    // the initializer treats this (like a refused connection) as
                    // "daemon still starting" and keeps waiting.
                    _logger?.LogWarning("RPC call to {Method} got HTTP {StatusCode} with no JSON-RPC body (daemon starting?)",
                        method, (int)response.StatusCode);
                    throw new HttpRequestException(
                        $"RPC call to {method} failed with status {(int)response.StatusCode} {response.StatusCode} (empty body)");
                }

                return jsonResponse != null ? jsonResponse.Result : default;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The caller gave up; that is not a timeout and not an error to log.
            throw new OperationCanceledException(ct);
        }
        catch (TaskCanceledException ex)
        {
            _logger?.LogError(ex, "RPC call to {Method} timed out", method);
            throw new TimeoutException($"RPC call to {method} timed out after {timeout.TotalSeconds:F0} seconds", ex);
        }
        catch (HttpRequestException ex)
        {
            _logger?.LogError(ex, "HTTP error calling RPC method {Method}", method);
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Unexpected error calling RPC method {Method}", method);
            throw;
        }
    }

    /// <summary>
    /// A command typed into the Console, run against EXACTLY the wallet the Console showed beside
    /// its prompt ("" = no wallet chosen: the node's own endpoint). The Console is the raw tool,
    /// so it never re-points the app and nothing is retried elsewhere: an unloaded wallet is an
    /// error. Refused while a wallet switch is unacknowledged, and when the wallet shown is no
    /// longer the active one — until 2026-11-09 the Console showed no wallet at all and followed
    /// the active one, so a <c>getbalance</c> could move the app to another wallet and the next
    /// <c>sendtoaddress</c> paid from it (bug-bounty report 2026-11-09).
    /// </summary>
    public async Task<string> ExecuteConsoleCommandAsync(string wallet, string method, object[] parameters)
    {
        // The same two questions every bound write answers (IWalletBinding, audit 2026-11-09):
        // nothing is bound while a switch is unacknowledged, and the wallet the Console showed
        // must still be the active one.
        _binding.BindActiveForWrite();
        if (!_binding.IsStillActive(wallet, out var active)) throw new ConsoleWalletChangedException(wallet, active);
        // The raw JSON result pretty-printed (or the bare value for a string result).
        return FormatResult(await CallPinnedWalletRpcAsync<JsonElement>(wallet, method, parameters));
    }

    /// <summary>A node-level command (<c>stop</c>, <c>getnetworkinfo</c>) on the node's own
    /// endpoint. No wallet is involved, so no wallet state can hold it up — the app must always
    /// be able to stop the daemon it started.</summary>
    public async Task<string> ExecuteNodeCommandAsync(string method, params object[] parameters)
        => FormatResult(await CallRpcAtAsync<JsonElement>(_rpcUrl, method, parameters));

    private static string FormatResult(JsonElement result)
    {
        if (result.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return "(no result)";
        return result.ValueKind == JsonValueKind.String
            ? result.GetString() ?? string.Empty
            : JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
    }

    public async Task<WalletInfo?> GetWalletInfoAsync()
    {
        return await CallWalletRpcAsync<WalletInfo>("getwalletinfo");
    }

    // ---- Provenance / ancestry (IAncestryRpc — see Services/Provenance) ----
    // Read-only calls behind the mint-ancestry tracer. Amounts cross the boundary in
    // SATOSHIS: the tracer's haircut is integer maths, and decimal BLZ would round.

    private static long ToSats(decimal blz) => (long)decimal.Round(blz * 100_000_000m, 0, MidpointRounding.AwayFromZero);

    public async Task<IReadOnlyList<Provenance.UnspentOutput>> ListUnspentAsync(CancellationToken ct = default)
    {
        var rows = await CallWalletRpcAsync<List<JsonElement>>("listunspent");
        return (rows ?? new List<JsonElement>()).Select(ToUnspent).ToList();
    }

    /// <summary>One <c>listunspent</c> row, amount in satoshis - the one reader of that shape.</summary>
    private static Provenance.UnspentOutput ToUnspent(JsonElement r) => new(
        r.GetProperty("txid").GetString() ?? string.Empty,
        r.GetProperty("vout").GetInt32(),
        ToSats(r.GetProperty("amount").GetDecimal()),
        r.TryGetProperty("address", out var a) ? a.GetString() : null,
        r.TryGetProperty("confirmations", out var c) ? c.GetInt32() : 0);

    /// <summary>
    /// The Consolidate card's coins: <c>listunspent 0</c> in EXACTLY <paramref name="wallet"/>, less
    /// anything the wallet cannot sign for (watch-only) or the node calls unsafe. The wallet's own
    /// outputs that are still confirming come back with 0 confirmations (the node calls those safe).
    /// </summary>
    public async Task<IReadOnlyList<Provenance.UnspentOutput>> ListSpendableCoinsAsync(string wallet, CancellationToken ct = default)
    {
        var rows = await CallPinnedWalletRpcAsync<List<JsonElement>>(wallet, "listunspent", 0);
        return (rows ?? new List<JsonElement>())
            .Where(r => !(r.TryGetProperty("spendable", out var sp) && sp.ValueKind == JsonValueKind.False))
            .Where(r => !(r.TryGetProperty("safe", out var sf) && sf.ValueKind == JsonValueKind.False))
            .Select(ToUnspent)
            .ToList();
    }

    /// <summary>
    /// One transaction, normalised for the tracer. Asks the WALLET first
    /// (<c>gettransaction</c>, whose envelope carries blockhash/height/time directly and
    /// needs no tx index) and falls back to the node-level <c>getrawtransaction</c> for
    /// ancestry that runs outside this wallet — that one needs <c>txindex=1</c>. Wallet
    /// first is never more calls and usually fewer: a mining wallet's coinbases are all
    /// its own, so it traces fully on a node with no tx index at all. Returns null when
    /// neither can read it — the tracer treats that as no ancestry (dilute, never invent).
    /// </summary>
    public async Task<Provenance.RawTransaction?> GetTransactionAsync(string txid, CancellationToken ct = default)
    {
        try
        {
            var wallet = await CallWalletRpcAsync<JsonElement>("gettransaction", txid, true, true);
            if (wallet.ValueKind == JsonValueKind.Object &&
                wallet.TryGetProperty("decoded", out var decoded))
                return ParseTransaction(decoded, wallet);
        }
        catch (RpcException) { /* -5 not ours / -18 no wallet loaded — try the node */ }
        catch (HttpRequestException) { /* daemon busy — still worth the node attempt */ }
        catch (TimeoutException) { }

        try
        {
            var raw = await CallRpcMethodAsync<JsonElement>("getrawtransaction", txid, true);
            if (raw.ValueKind == JsonValueKind.Object) return ParseTransaction(raw, raw);
        }
        catch (RpcException) { /* -5 without txindex: genuinely unreadable here */ }
        catch (HttpRequestException) { }
        catch (TimeoutException) { }

        return null;
    }

    /// <summary>Transactions per JSON-RPC batch request. The daemon runs a batch on one
    /// worker thread serially, so a batch is about round trips, not daemon parallelism.</summary>
    private const int TxBatchSize = 100;

    /// <summary>Batches in flight at once. blazecoind serves RPC on 4 threads by default
    /// (`-rpcthreads`); more than that only queues behind `-rpcworkqueue` and starts
    /// drawing 503s.</summary>
    private const int TxBatchParallelism = 4;

    // Adaptive read order for the batch path. A mining wallet owns every coinbase it
    // holds, so the wallet answers everything and the node is never asked; the payout
    // wallet owns almost none of the 150,000 coinbases behind its main coin, so asking
    // the wallet first costs a wasted round trip per batch. Once the wallet has missed
    // most of a fair sample, the node (with its tx index) is asked first instead.
    private int _ancestryWalletTries, _ancestryWalletHits;
    private const int AncestryOrderSample = 500;

    private bool AncestryNodeFirst =>
        _ancestryWalletTries >= AncestryOrderSample &&
        _ancestryWalletHits * 4 < _ancestryWalletTries;   // under 25 % answered by the wallet

    /// <summary>
    /// The batched form of <see cref="GetTransactionAsync"/>: the same wallet-then-node
    /// lookup, but as JSON-RPC batch requests of <see cref="TxBatchSize"/>, up to
    /// <see cref="TxBatchParallelism"/> in flight. Coinbases read from the node also get
    /// their block height filled in here (one `getblockheader` batch) so the tracer
    /// needs no further call per block. Anything unreadable comes back null.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, Provenance.RawTransaction?>> GetTransactionsAsync(
        IReadOnlyList<string> txids, CancellationToken ct = default)
    {
        var result = new Dictionary<string, Provenance.RawTransaction?>(StringComparer.OrdinalIgnoreCase);
        if (txids.Count == 0) return result;

        using var gate = new SemaphoreSlim(TxBatchParallelism);
        var chunks = txids.Distinct(StringComparer.OrdinalIgnoreCase).Chunk(TxBatchSize)
            .Select(async chunk =>
            {
                await gate.WaitAsync(ct);
                try { return await FetchTransactionChunkAsync(chunk, ct); }
                finally { gate.Release(); }
            })
            .ToList();

        foreach (var chunk in await Task.WhenAll(chunks))
            foreach (var (id, tx) in chunk) result[id] = tx;
        foreach (var id in txids) result.TryAdd(id, null);
        return result;
    }

    private async Task<Dictionary<string, Provenance.RawTransaction?>> FetchTransactionChunkAsync(string[] chunk, CancellationToken ct)
    {
        var found = new Dictionary<string, Provenance.RawTransaction?>(StringComparer.OrdinalIgnoreCase);
        var pending = new List<string>(chunk);
        var walletUrl = WalletUrl();
        var haveWallet = walletUrl != _rpcUrl;

        async Task AskWalletAsync()
        {
            if (!haveWallet || pending.Count == 0) return;
            var replies = await PostBatchAsync(walletUrl,
                pending.Select(id => ("gettransaction", new object[] { id, true, true })).ToList(), ct);
            if (replies is null) return;   // transport trouble: the node pass still runs
            var hits = 0;
            var still = new List<string>();
            for (var i = 0; i < pending.Count; i++)
            {
                var (res, err) = replies[i];
                if (err is null && res.ValueKind == JsonValueKind.Object && res.TryGetProperty("decoded", out var decoded))
                {
                    found[pending[i]] = ParseTransaction(decoded, res);
                    hits++;
                }
                else still.Add(pending[i]);   // -5 not ours (or any other refusal): try the node
            }
            Interlocked.Add(ref _ancestryWalletTries, pending.Count);
            Interlocked.Add(ref _ancestryWalletHits, hits);
            pending = still;
        }

        async Task AskNodeAsync()
        {
            if (pending.Count == 0) return;
            var replies = await PostBatchAsync(_rpcUrl,
                pending.Select(id => ("getrawtransaction", new object[] { id, true })).ToList(), ct);
            if (replies is null) return;
            var still = new List<string>();
            var parsed = new List<Provenance.RawTransaction>();
            for (var i = 0; i < pending.Count; i++)
            {
                var (res, err) = replies[i];
                if (err is null && res.ValueKind == JsonValueKind.Object)
                {
                    var tx = ParseTransaction(res, res);
                    found[pending[i]] = tx;
                    parsed.Add(tx);
                }
                else still.Add(pending[i]);   // -5 without txindex: genuinely unreadable here
            }
            pending = still;

            // getrawtransaction carries the block hash but not the height; the tracer
            // only needs a height for coinbases (their origin), so fill just those.
            var needHeight = parsed.Where(t => t.IsCoinbase && t.BlockHeight is null && t.BlockHash is not null).ToList();
            if (needHeight.Count == 0) return;
            var headers = await PostBatchAsync(_rpcUrl,
                needHeight.Select(t => ("getblockheader", new object[] { t.BlockHash! })).ToList(), ct);
            if (headers is null) return;
            for (var i = 0; i < needHeight.Count; i++)
            {
                var (res, err) = headers[i];
                if (err is not null || res.ValueKind != JsonValueKind.Object) continue;
                var t = needHeight[i];
                found[t.TxId] = t with
                {
                    BlockHeight = res.GetProperty("height").GetInt64(),
                    BlockTimeUtc = t.BlockTimeUtc ??
                        DateTimeOffset.FromUnixTimeSeconds(res.GetProperty("time").GetInt64()).UtcDateTime
                };
            }
        }

        if (AncestryNodeFirst)
        {
            await AskNodeAsync();
            await AskWalletAsync();
        }
        else
        {
            await AskWalletAsync();
            await AskNodeAsync();
        }
        return found;
    }

    /// <summary>
    /// One JSON-RPC batch (an array of requests in a single POST, which Core answers with
    /// an array in the same order). Returns one (result, error code) per call — a
    /// per-item RPC error is data here, not an exception, and is NOT logged: the
    /// ancestry walk asks the wallet about thousands of transactions it doesn't own and
    /// every one of those is an expected -5. Null means the whole batch failed at the
    /// transport (the daemon busy past the retries, an unparseable body), so the caller
    /// can try another source or give up honestly.
    /// </summary>
    private async Task<IReadOnlyList<(JsonElement Result, int? ErrorCode)>?> PostBatchAsync(
        string url, IReadOnlyList<(string Method, object[] Params)> calls, CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(HistoryReadTimeout);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

        var firstId = Interlocked.Add(ref _requestId, calls.Count) - calls.Count + 1;
        var payload = JsonSerializer.Serialize(calls.Select((c, i) => new
        {
            jsonrpc = "1.0",
            id = firstId + i,
            method = c.Method,
            @params = c.Params
        }));

        try
        {
            for (var attempt = 1; ; attempt++)
            {
                using var content = new StringContent(payload, Encoding.UTF8, "application/json");
                var response = await _httpClient.PostAsync(url, content, cts.Token);
                var rawBody = await response.Content.ReadAsStringAsync(cts.Token);

                if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
                {
                    if (attempt <= BusyRetryDelaysMs.Length)
                    {
                        await Task.Delay(BusyRetryDelaysMs[attempt - 1], cts.Token);
                        continue;
                    }
                    _logger?.LogWarning("Daemon still busy on a {Count}-call batch after {Attempts} attempts (HTTP 503)",
                        calls.Count, attempt);
                    return null;
                }

                List<RpcResponse<JsonElement>>? replies = null;
                if (!string.IsNullOrWhiteSpace(rawBody))
                {
                    try { replies = JsonSerializer.Deserialize<List<RpcResponse<JsonElement>>>(rawBody, JsonOpts); }
                    catch (JsonException) { /* not a batch envelope — fall through */ }
                }
                if (replies is null)
                {
                    _logger?.LogWarning("Batch of {Count} {Method} calls got HTTP {StatusCode} without a batch body",
                        calls.Count, calls[0].Method, (int)response.StatusCode);
                    return null;
                }

                // Answers come back keyed by id; a missing one is treated as an error.
                var byId = replies.ToDictionary(r => r.Id);
                var ordered = new (JsonElement, int?)[calls.Count];
                for (var i = 0; i < calls.Count; i++)
                {
                    ordered[i] = byId.TryGetValue(firstId + i, out var r)
                        ? (r.Result, r.Error?.Code)
                        : (default, -1);
                }
                return ordered;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            _logger?.LogWarning("Batch of {Count} {Method} calls timed out after {Seconds:F0}s",
                calls.Count, calls[0].Method, HistoryReadTimeout.TotalSeconds);
            return null;
        }
        catch (HttpRequestException ex)
        {
            _logger?.LogWarning(ex, "HTTP error on a batch of {Count} {Method} calls", calls.Count, calls[0].Method);
            return null;
        }
    }

    // ---- Quantum exposure (IExposureRpc — see Services/Quantum) ----
    // ListUnspentAsync above serves this slice too (same signature as IAncestryRpc's).

    /// <summary>Distinct txids of the wallet's own sends, oldest-first pages via listtransactions.</summary>
    public async Task<IReadOnlyList<string>> ListSpendingTxIdsAsync(int maxTransactions = 100_000, CancellationToken ct = default)
    {
        // ONE listtransactions call for the whole history (newest first, up to maxTransactions rows).
        // Paging with count/skip was quadratic — every page walks all the newer rows again — so a
        // 65,702-transaction mining wallet sat at "listing" for about five minutes. One pass takes
        // seconds; HistoryReadTimeout covers a busy daemon.
        //
        // maxTransactions is the size of ONE read, not a ceiling on the history: a read that comes
        // back full is followed by the next one (skip), until one comes back short. It used to stop
        // after the first read, so in a wallet with more than 100,000 history rows (receives count
        // too: a mining wallet gets there on coinbase rows alone) the older sends were never looked
        // at and the exposure scanner called their addresses UNEXPOSED (bug-bounty report
        // 2026-11-18). A later read that FAILS throws: half a history must not pass for a whole one.
        var page = Math.Max(1, maxTransactions);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ids = new List<string>();
        for (var skip = 0; ; skip += page)
        {
            ct.ThrowIfCancellationRequested();
            var rows = await CallWalletRpcWithTimeoutAsync<List<JsonElement>>(
                "listtransactions", HistoryReadTimeout, "*", page, skip);
            if (rows is null)
            {
                if (skip == 0) break;   // as before: an unreadable first read is an empty history to the caller
                throw new InvalidOperationException("The wallet's history could not be read to the end; the result would be incomplete.");
            }
            foreach (var row in rows)
            {
                if (row.TryGetProperty("category", out var cat) && cat.GetString() == "send" &&
                    row.TryGetProperty("txid", out var t) && t.GetString() is { Length: > 0 } id && seen.Add(id))
                    ids.Add(id);
            }
            if (rows.Count < page) break;
        }
        return ids;
    }

    /// <summary>scriptSig hex of every non-coinbase input of a wallet tx (gettransaction … verbose).</summary>
    public async Task<IReadOnlyList<string>> GetInputScriptSigHexAsync(string txid, CancellationToken ct = default)
    {
        var wallet = await CallWalletRpcAsync<JsonElement>("gettransaction", txid, true, true);
        var result = new List<string>();
        if (wallet.ValueKind != JsonValueKind.Object ||
            !wallet.TryGetProperty("decoded", out var decoded) ||
            !decoded.TryGetProperty("vin", out var vin) || vin.ValueKind != JsonValueKind.Array)
            return result;
        foreach (var v in vin.EnumerateArray())
        {
            if (v.TryGetProperty("coinbase", out _)) continue;
            if (v.TryGetProperty("scriptSig", out var ss) && ss.TryGetProperty("hex", out var hex) &&
                hex.GetString() is { Length: > 0 } h)
                result.Add(h);
        }
        return result;
    }

    // ---- Minting in the active wallet (IAddressMintRpc — see Services/Quantum) ----
    // 2026-09-28: a large move into a new wallet landed on LEGACY B… addresses because
    // every address the GUI mints is legacy (GetNewAddressAsync below). This path asks for "pq"
    // explicitly and refuses anything that does not come back as a mainnet BQ… address.

    public Task<Quantum.PqAddressResult> GetNewPostQuantumAddressAsync(string label, CancellationToken ct = default)
        => MintPostQuantumAsync(() => CallWalletRpcAsync<string>("getnewaddress", label, "pq"));

    /// <summary>One mapping of every "cannot do post-quantum" refusal, whichever wallet URL the call hit.</summary>
    private static async Task<Quantum.PqAddressResult> MintPostQuantumAsync(Func<Task<string?>> call)
    {
        string? address;
        try
        {
            address = await call();
        }
        catch (RpcException ex)
        {
            var msg = ex.Message ?? "";
            // 2.1.0 wallet/rpc/addresses.cpp: a descriptor wallet made before P2PQH support has no PQ SPKM.
            if (msg.Contains("no post-quantum", StringComparison.OrdinalIgnoreCase))
                return Quantum.PqAddressResult.Fail(Quantum.PqAddressOutcome.WalletHasNoPqKeys, msg);
            if (msg.Contains("Legacy wallets cannot provide", StringComparison.OrdinalIgnoreCase))
                return Quantum.PqAddressResult.Fail(Quantum.PqAddressOutcome.LegacyWallet, msg);
            // A pre-2.1.0 daemon: ParseOutputType("pq") fails -> -5 "Unknown address type 'pq'".
            if (msg.Contains("Unknown address type", StringComparison.OrdinalIgnoreCase))
                return Quantum.PqAddressResult.Fail(Quantum.PqAddressOutcome.DaemonTooOld, msg);
            return Quantum.PqAddressResult.Fail(Quantum.PqAddressOutcome.Failed, msg);
        }
        if (!Mining.BitcoinProtocol.IsPostQuantumAddress(address))
            return Quantum.PqAddressResult.Fail(Quantum.PqAddressOutcome.Failed,
                $"the daemon returned '{address}', which is not a post-quantum BQ… address");
        return Quantum.PqAddressResult.Ok(address!.Trim());
    }

    public async Task<string?> GetNewLegacyAddressAsync(string label, CancellationToken ct = default)
        => await GetNewAddressAsync(label);

    public Task<bool?> CanMintPostQuantumAsync(CancellationToken ct = default)
        => HasPostQuantumKeysCoreAsync(() => CallWalletRpcAsync<JsonElement>("listdescriptors"));

    private static async Task<bool?> HasPostQuantumKeysCoreAsync(Func<Task<JsonElement>> listDescriptors)
    {
        try
        {
            // Public descriptors only (no private keys, no unlock needed). A wallet made on 2.1.0+, or
            // given PQ chains by importdescriptors, lists an ACTIVE external pqkh(...) descriptor.
            var r = await listDescriptors();
            if (r.ValueKind != JsonValueKind.Object || !r.TryGetProperty("descriptors", out var list) || list.ValueKind != JsonValueKind.Array)
                return null;
            foreach (var d in list.EnumerateArray())
            {
                var desc = d.TryGetProperty("desc", out var s) ? s.GetString() : null;
                var active = d.TryGetProperty("active", out var a) && a.ValueKind == JsonValueKind.True;
                var internalChain = d.TryGetProperty("internal", out var i) && i.ValueKind == JsonValueKind.True;
                if (active && !internalChain && desc is not null && desc.StartsWith("pqkh(", StringComparison.Ordinal)) return true;
            }
            return false;
        }
        catch (RpcException ex) when (ex.Code == -4)
        {
            return false;   // "listdescriptors is not available for non-descriptor wallets" — a legacy wallet
        }
        catch (RpcException) { return null; }
        catch (HttpRequestException) { return null; }
        catch (TimeoutException) { return null; }
    }

    // ---- A flow bound to one wallet (IBoundWalletRpc — the Quantum sweep, the vintage send) ----
    // The same calls as above against EXACTLY the wallet the flow was bound to, never the active
    // one (audit 2026-11-09: a sweep's destination and a vintage send's change were minted in
    // whichever wallet was active at that moment). An unloaded wallet is an error, not a detour.

    public Task<Quantum.PqAddressResult> MintPostQuantumAddressAsync(string wallet, string label, CancellationToken ct = default)
        => MintPostQuantumAsync(() => CallPinnedWalletRpcAsync<string>(wallet, "getnewaddress", label, "pq"));

    public async Task<string?> MintLegacyAddressAsync(string wallet, string label, CancellationToken ct = default)
        => await CallPinnedWalletRpcAsync<string>(wallet, "getnewaddress", label, "legacy");

    public Task<bool?> HasPostQuantumKeysAsync(string wallet, CancellationToken ct = default)
        => HasPostQuantumKeysCoreAsync(() => CallPinnedWalletRpcAsync<JsonElement>(wallet, "listdescriptors"));

    public Task<bool?> OwnsAddressAsync(string wallet, string address, CancellationToken ct = default)
        => IsMineCoreAsync(() => CallPinnedWalletRpcAsync<JsonElement>(wallet, "getaddressinfo", address));

    private static async Task<bool?> IsMineCoreAsync(Func<Task<JsonElement>> call)
    {
        try
        {
            var info = await call();
            if (info.ValueKind == JsonValueKind.Object && info.TryGetProperty("ismine", out var m) &&
                m.ValueKind is JsonValueKind.True or JsonValueKind.False)
                return m.GetBoolean();
            return null;
        }
        catch (RpcException) { return null; }
        catch (HttpRequestException) { return null; }
        catch (TimeoutException) { return null; }
    }

    // ---- Post-quantum wallet creation (IPostQuantumWalletRpc — see Services/Quantum) ----
    // Every call names its wallet explicitly: the new wallet is never the window's active one.

    private string UrlOfWallet(string wallet) => $"{_rpcUrl.TrimEnd('/')}/wallet/{Uri.EscapeDataString(wallet)}";

    public async Task<IReadOnlyList<string>> ListWalletNamesAsync(CancellationToken ct = default)
        => await ListWalletDirAsync();

    public async Task CreatePostQuantumWalletAsync(string name, string? passphrase, CancellationToken ct = default)
    {
        // createwallet wallet_name disable_private_keys blank passphrase avoid_reuse descriptors load_on_startup:
        // a descriptor wallet, NOT blank (so it gets its key chains - PQ included - at birth), encrypted at
        // creation when a passphrase is given (null = unencrypted, and no passphrase travels at all), and not
        // added to the node's startup list (it is unloaded again straight away).
        await CallRpcAtAsync<LoadWalletResult>(_rpcUrl, "createwallet", LongWalletOpTimeout,
            name, false, false, passphrase!, false, true, false);
    }

    public async Task<bool?> IsEncryptedInAsync(string wallet, CancellationToken ct = default)
    {
        try
        {
            // An encrypted wallet reports unlocked_until (0 when locked); an unencrypted one omits the field.
            var info = await CallRpcAtAsync<JsonElement>(UrlOfWallet(wallet), "getwalletinfo");
            if (info.ValueKind != JsonValueKind.Object) return null;
            return info.TryGetProperty("unlocked_until", out _);
        }
        catch (RpcException) { return null; }
        catch (HttpRequestException) { return null; }
        catch (TimeoutException) { return null; }
    }

    public Task<Quantum.PqAddressResult> GetNewPostQuantumAddressInAsync(string wallet, string label, CancellationToken ct = default)
        => MintPostQuantumAsync(() => CallRpcAtAsync<string>(UrlOfWallet(wallet), "getnewaddress", label, "pq"));

    public Task<bool?> IsMineInAsync(string wallet, string address, CancellationToken ct = default)
        => IsMineCoreAsync(() => CallRpcAtAsync<JsonElement>(UrlOfWallet(wallet), "getaddressinfo", address));

    public async Task BackupWalletToAsync(string wallet, string destination, CancellationToken ct = default)
        => await BackupWalletAsync(destination, wallet);

    public async Task UnloadWalletByNameAsync(string wallet, CancellationToken ct = default)
        => await UnloadWalletAsync(wallet);

    // ---- Signed messages (IMessageSigningRpc — the Sign Message page, 2026-10-08) ----
    // Explicit wallet on every call: the address being proved may live in a wallet other than
    // the window's active one, and the active wallet is never switched behind the user's back.

    public async Task<IReadOnlyList<string>> ListLoadedWalletsAsync(CancellationToken ct = default)
        => await CallRpcAtAsync<List<string>>(_rpcUrl, "listwallets", DefaultRpcTimeout) ?? new List<string>();

    public async Task<string?> FindWalletOwningAsync(string address, CancellationToken ct = default)
    {
        var loaded = await ListLoadedWalletsAsync(ct);
        // Active wallet first — the common case answers in one call.
        var active = _walletContext.Active;
        var order = string.IsNullOrEmpty(active) || !loaded.Contains(active)
            ? loaded
            : new[] { active }.Concat(loaded.Where(w => w != active)).ToList();
        foreach (var w in order)
        {
            if (await IsMineInAsync(w, address, ct) == true) return w;
        }
        return null;
    }

    public async Task<bool?> IsLockedInAsync(string wallet, CancellationToken ct = default)
    {
        try
        {
            var info = await CallRpcAtAsync<JsonElement>(UrlOfWallet(wallet), "getwalletinfo");
            if (info.ValueKind != JsonValueKind.Object) return null;
            // unencrypted wallets omit unlocked_until; encrypted ones report 0 while locked.
            if (!info.TryGetProperty("unlocked_until", out var u)) return false;
            return u.ValueKind == JsonValueKind.Number && u.GetInt64() == 0;
        }
        catch (RpcException) { return null; }
        catch (HttpRequestException) { return null; }
        catch (TimeoutException) { return null; }
    }

    public async Task UnlockInAsync(string wallet, string passphrase, int seconds, CancellationToken ct = default)
        => await CallRpcAtAsync<object>(UrlOfWallet(wallet), "walletpassphrase", passphrase, seconds);

    public async Task LockInAsync(string wallet, CancellationToken ct = default)
        => await CallRpcAtAsync<object>(UrlOfWallet(wallet), "walletlock");

    public async Task<string> SignMessageInAsync(string wallet, string address, string message, CancellationToken ct = default)
        => await CallRpcAtAsync<string>(UrlOfWallet(wallet), "signmessage", address, message)
           ?? throw new RpcException(-1, "The daemon returned no signature.");

    public async Task<bool?> VerifyMessageAsync(string address, string signature, string message, CancellationToken ct = default)
    {
        try
        {
            return await CallRpcAtAsync<bool?>(_rpcUrl, "verifymessage", address, signature, message);
        }
        catch (RpcException) { return null; }   // the fork reports a malformed PQ signature as an error, not false
    }

    // ---- Vintage sends (IVintageSendRpc) ----
    // Raw-transaction path on purpose: sendtoaddress/fundrawtransaction pick their own
    // inputs and may re-order outputs, and under FIFO either of those silently sends
    // different satoshis than the plan promised.

    public async Task<string?> CreateRawTransactionAsync(
        IReadOnlyList<(string TxId, int Vout)> inputs,
        IReadOnlyList<(string Address, long Satoshis)> outputs,
        CancellationToken ct = default)
    {
        // Outputs go as an ARRAY of single-key objects: that form preserves ORDER and
        // tolerates the same address appearing twice (leading + trailing change).
        var ins = inputs.Select(i => new { txid = i.TxId, vout = i.Vout }).ToArray();
        var outs = outputs
            .Select(o => new Dictionary<string, string>
            {
                [o.Address] = (o.Satoshis / 100_000_000m).ToString("0.00000000", CultureInfo.InvariantCulture)
            })
            .ToArray();
        return await CallRpcMethodAsync<string>("createrawtransaction", ins, outs);
    }

    /// <summary>Signed by EXACTLY <paramref name="wallet"/> — the wallet the plan was made on — or
    /// not at all (audit 2026-11-09: it was signed by whichever wallet was active at that moment).</summary>
    public async Task<string?> SignRawTransactionAsync(string wallet, string rawHex, CancellationToken ct = default)
    {
        var signed = await CallPinnedWalletRpcAsync<JsonElement>(wallet, "signrawtransactionwithwallet", rawHex);
        if (signed.ValueKind != JsonValueKind.Object) return null;
        if (signed.TryGetProperty("complete", out var complete) && !complete.GetBoolean()) return null;
        return signed.TryGetProperty("hex", out var hex) ? hex.GetString() : null;
    }

    public async Task<string?> SendRawTransactionAsync(string signedHex, CancellationToken ct = default)
        => await CallRpcMethodAsync<string>("sendrawtransaction", signedHex);

    public async Task<Provenance.BlockRef?> GetBlockRefAsync(string blockHash, CancellationToken ct = default)
    {
        try
        {
            var header = await CallRpcMethodAsync<JsonElement>("getblockheader", blockHash);
            if (header.ValueKind != JsonValueKind.Object) return null;
            return new Provenance.BlockRef(
                header.GetProperty("height").GetInt64(),
                DateTimeOffset.FromUnixTimeSeconds(header.GetProperty("time").GetInt64()).UtcDateTime);
        }
        catch (RpcException) { return null; }
        catch (HttpRequestException) { return null; }
    }

    /// <summary>Shapes a decoded transaction; <paramref name="envelope"/> may carry the
    /// block fields (gettransaction has them at the top level, getrawtransaction inline).</summary>
    private static Provenance.RawTransaction ParseTransaction(JsonElement tx, JsonElement envelope)
    {
        var inputs = new List<Provenance.RawTxInput>();
        var isCoinbase = false;
        if (tx.TryGetProperty("vin", out var vin) && vin.ValueKind == JsonValueKind.Array)
        {
            foreach (var i in vin.EnumerateArray())
            {
                if (i.TryGetProperty("coinbase", out _)) { isCoinbase = true; continue; }
                inputs.Add(new Provenance.RawTxInput(
                    i.TryGetProperty("txid", out var t) ? t.GetString() : null,
                    i.TryGetProperty("vout", out var v) ? v.GetInt32() : 0));
            }
        }

        var outputs = new List<Provenance.RawTxOutput>();
        if (tx.TryGetProperty("vout", out var vout) && vout.ValueKind == JsonValueKind.Array)
        {
            foreach (var o in vout.EnumerateArray())
                outputs.Add(new Provenance.RawTxOutput(
                    o.TryGetProperty("n", out var n) ? n.GetInt32() : 0,
                    ToSats(o.TryGetProperty("value", out var val) ? val.GetDecimal() : 0m)));
        }

        static long? Height(JsonElement e) =>
            e.TryGetProperty("blockheight", out var h) && h.ValueKind == JsonValueKind.Number ? h.GetInt64() : null;
        static DateTime? Time(JsonElement e) =>
            e.TryGetProperty("blocktime", out var t) && t.ValueKind == JsonValueKind.Number
                ? DateTimeOffset.FromUnixTimeSeconds(t.GetInt64()).UtcDateTime : null;
        static string? Hash(JsonElement e) =>
            e.TryGetProperty("blockhash", out var b) ? b.GetString() : null;

        return new Provenance.RawTransaction(
            tx.TryGetProperty("txid", out var id) ? id.GetString() ?? string.Empty : string.Empty,
            isCoinbase,
            Hash(envelope) ?? Hash(tx),
            Height(envelope) ?? Height(tx),
            Time(envelope) ?? Time(tx),
            inputs,
            outputs);
    }

    // ---- Wallet encryption / passphrase (Security page) ----
    // encryptwallet returns a status message; the rest return null on success and
    // throw RpcException on failure (e.g. -14 wrong passphrase, -15 already
    // encrypted, -16 unencrypted wallet).
    public async Task<string?> EncryptWalletAsync(string passphrase)
        => await CallWalletRpcAsync<string>("encryptwallet", passphrase);

    public async Task ChangeWalletPassphraseAsync(string oldPassphrase, string newPassphrase)
        => await CallWalletRpcAsync<object>("walletpassphrasechange", oldPassphrase, newPassphrase);

    public async Task UnlockWalletAsync(string passphrase, int seconds)
        => await CallWalletRpcAsync<object>("walletpassphrase", passphrase, seconds);

    public async Task LockWalletAsync()
        => await CallWalletRpcAsync<object>("walletlock");

    public async Task<Balance?> GetBalanceAsync()
    {
        var balance = await CallWalletRpcAsync<decimal>("getbalance");
        return new Balance { Total = balance };
    }

    public async Task<WalletBalances?> GetBalancesAsync()
        => await CallWalletRpcAsync<WalletBalances>("getbalances");

    public async Task<List<Transaction>?> ListTransactionsAsync(int count = 10)
    {
        return await CallWalletRpcAsync<List<Transaction>>("listtransactions", "*", count);
    }

    /// <summary>Load the wallet's FULL transaction history by paging
    /// <c>listtransactions "*" batch skip</c> until a short page signals the end
    /// (Core returns at most <paramref name="batch"/> rows per call). The pages come
    /// back as overlapping recency windows, so the caller should sort the combined
    /// list by time; <paramref name="maxTotal"/> is a safety cap for huge wallets.</summary>
    public async Task<List<Transaction>?> ListAllTransactionsAsync(int batch = 1000, int maxTotal = 100_000)
    {
        var all = new List<Transaction>();
        int skip = 0;
        while (all.Count < maxTotal)
        {
            var page = await CallWalletRpcAsync<List<Transaction>>("listtransactions", "*", batch, skip);
            if (page is null || page.Count == 0) break;
            all.AddRange(page);
            if (page.Count < batch) break;   // reached the oldest transaction
            skip += batch;
        }
        return all;
    }

    public async Task<string?> GetNewAddressAsync(string label = "")
    {
        // Legacy P2PKH (B...) — segwit is consensus-disabled on Blazecoin V2,
        // so bech32/segwit addresses (blz1q...) would lock funds unrecoverably.
        return await CallWalletRpcAsync<string>("getnewaddress", label, "legacy");
    }

    public async Task SetLabelAsync(string address, string label)
    {
        await CallWalletRpcAsync<object>("setlabel", address, label);
    }

    public Task<List<AddressBook.AddressBookEntry>> ListLabelledAddressesAsync()
        => ListLabelledAddressesCoreAsync(
            () => CallWalletRpcAsync<List<string>>("listlabels"),
            label => CallWalletRpcAsync<JsonElement>("getaddressesbylabel", label));

    // ---- The saved receive-address list (Receive.IReceiveListRpc) ----
    // The same two calls against EXACTLY the wallet whose list is being filled or labelled
    // (bug-bounty report 2026-12-23: the list followed no wallet at all, and its label edits went
    // to whichever wallet was active). An unloaded wallet is an error, never a detour to another.

    public Task<List<AddressBook.AddressBookEntry>> ListLabelledAddressesInAsync(string wallet, CancellationToken ct = default)
        => ListLabelledAddressesCoreAsync(
            () => CallPinnedWalletRpcAsync<List<string>>(wallet, "listlabels"),
            label => CallPinnedWalletRpcAsync<JsonElement>(wallet, "getaddressesbylabel", label));

    public async Task SetLabelInAsync(string wallet, string address, string label, CancellationToken ct = default)
    {
        // A write: nothing is bound while a switch the app made itself is unacknowledged, and the
        // wallet named must still be the one on screen (IWalletBinding, as every bound write).
        _binding.BindActiveForWrite();
        if (!_binding.IsStillActive(wallet, out var active))
            throw new RpcException(-4, $"The active wallet is now \"{active}\", not \"{wallet}\", so the label was not changed.");
        await CallPinnedWalletRpcAsync<object>(wallet, "setlabel", address, label);
    }

    /// <summary>One reading of the two answers, whichever wallet URL the calls hit.</summary>
    private static async Task<List<AddressBook.AddressBookEntry>> ListLabelledAddressesCoreAsync(
        Func<Task<List<string>?>> listLabels, Func<string, Task<JsonElement>> addressesByLabel)
    {
        // listlabels → ["", "payout-hot-main", ...]; getaddressesbylabel <label> → { "B...": { "purpose": "receive"|"send" } }.
        // Only "receive" addresses belong on the Receive page ("send" = address-book entries for foreign addresses).
        var result = new List<AddressBook.AddressBookEntry>();
        var labels = await listLabels() ?? new List<string>();
        foreach (var label in labels)
        {
            var map = await addressesByLabel(label);
            if (map.ValueKind != JsonValueKind.Object) continue;
            foreach (var p in map.EnumerateObject())
            {
                var purpose = p.Value.ValueKind == JsonValueKind.Object && p.Value.TryGetProperty("purpose", out var pu) ? pu.GetString() : "receive";
                if (!string.Equals(purpose, "receive", StringComparison.OrdinalIgnoreCase)) continue;
                result.Add(new AddressBook.AddressBookEntry { Address = p.Name, Label = label });
            }
        }
        return result;
    }
    public async Task<string?> SendToAddressAsync(string address, decimal amount, bool subtractFeeFromAmount = false)
    {
        // sendtoaddress positional args: address, amount, comment, comment_to,
        // subtractfeefromamount. With subtractfeefromamount=true the fee is taken OUT
        // of the amount (so a full-balance "Send Max" can zero the wallet — otherwise
        // amount+fee > balance and the daemon returns -4 "Insufficient funds").
        return subtractFeeFromAmount
            ? await CallWalletRpcAsync<string>("sendtoaddress", address, amount, "", "", true)
            : await CallWalletRpcAsync<string>("sendtoaddress", address, amount);
    }

    /// <summary>
    /// <see cref="SendToAddressAsync"/> against EXACTLY <paramref name="wallet"/> — the wallet
    /// the payment was reviewed on or the auto-payout was armed on ("" = the node's default
    /// wallet endpoint). If that wallet is not loaded the send fails with
    /// <see cref="WalletNotLoadedException"/>; it is never executed from another wallet.
    /// </summary>
    public async Task<string?> SendFromWalletAsync(string wallet, string address, decimal amount, bool subtractFeeFromAmount = false)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        return subtractFeeFromAmount
            ? await CallPinnedWalletRpcAsync<string>(wallet, "sendtoaddress", address, amount, "", "", true)
            : await CallPinnedWalletRpcAsync<string>(wallet, "sendtoaddress", address, amount);
    }

    // ---- Sends with a chosen change type (ISendRpc — see Services/Send) ----
    // sendtoaddress cannot pick the change type, so a request that names one goes through `send`,
    // whose options carry change_type. A request without one keeps the exact sendtoaddress path.

    public async Task<string?> SendAsync(Send.SendRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        // A request that names its wallet (the one it was reviewed on) runs against that wallet
        // and no other; one that does not goes to the active wallet, without any -18 retry.
        if (request.ChangeType is null)
            return request.Wallet is string pinned
                ? await SendFromWalletAsync(pinned, request.Address, request.Amount, request.SubtractFeeFromAmount)
                : await SendToAddressAsync(request.Address, request.Amount, request.SubtractFeeFromAmount);

        var options = new Dictionary<string, object> { ["change_type"] = request.ChangeType };
        if (request.SubtractFeeFromAmount) options["subtract_fee_from_outputs"] = new[] { 0 };
        var outputs = new[] { new Dictionary<string, decimal> { [request.Address] = request.Amount } };
        // send outputs conf_target estimate_mode fee_rate options
        var r = request.Wallet is string wallet
            ? await CallPinnedWalletRpcAsync<JsonElement>(wallet, "send", outputs, null!, "unset", null!, options)
            : await CallWalletRpcAsync<JsonElement>("send", outputs, null!, "unset", null!, options);
        if (r.ValueKind != JsonValueKind.Object) return null;
        var complete = r.TryGetProperty("complete", out var c) && c.ValueKind == JsonValueKind.True;
        return complete && r.TryGetProperty("txid", out var t) ? t.GetString() : null;
    }

    public async Task<decimal?> EstimateFeeAsync(Send.SendRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        // The estimate is for the wallet the request names — the one the send will leave — exactly
        // as SendAsync is (audit 2026-11-09: it never read request.Wallet and priced the ACTIVE
        // wallet's coins, so the fee on the review could belong to a different wallet).
        if (request.ChangeType is null)
            return await EstimateSendFeeAsync(request.Wallet, request.Address, request.Amount, request.SubtractFeeFromAmount);
        try
        {
            var outputs = new Dictionary<string, decimal> { [request.Address] = request.Amount };
            var raw = await CallRpcMethodAsync<string>("createrawtransaction", new object[0], outputs);
            if (string.IsNullOrEmpty(raw)) return null;
            var options = new Dictionary<string, object> { ["change_type"] = request.ChangeType };
            if (request.SubtractFeeFromAmount) options["subtractFeeFromOutputs"] = new[] { 0 };
            var funded = await FundDryRunAsync(request.Wallet, raw, options);
            return funded?.Fee;
        }
        catch (WalletSwitchPendingException) { throw; }   // not "unknown": the page must say why (see EstimateSendFeeAsync)
        catch
        {
            return null;   // best-effort, like EstimateSendFeeAsync
        }
    }

    /// <summary>The fee dry run (<c>fundrawtransaction</c>, nothing is broadcast) against exactly
    /// <paramref name="wallet"/> when the request names one, else the active wallet — where it is
    /// held while a wallet switch is unacknowledged, like every call that is not a plain read.</summary>
    private Task<FundRawResult?> FundDryRunAsync(string? wallet, params object[] parameters) =>
        wallet is null
            ? CallWalletRpcAsync<FundRawResult>("fundrawtransaction", parameters)
            : CallPinnedWalletRpcAsync<FundRawResult>(wallet, "fundrawtransaction", parameters);

    /// <summary>Best-effort precheck so the Send page can reject a malformed/mistyped
    /// address with a clear message up front instead of a cryptic RPC error at send
    /// time. `validateaddress` is a pure node call (no wallet, no broadcast). Returns
    /// null on any failure so a daemon hiccup never blocks a send — the actual send
    /// path and the offline panel handle real connectivity problems.</summary>
    public async Task<bool?> ValidateAddressAsync(string address)
    {
        try
        {
            var r = await CallRpcMethodAsync<ValidateAddressResult>("validateaddress", address);
            return r?.IsValid;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Estimate the network fee for a send WITHOUT broadcasting: build an
    /// unsigned raw tx paying <paramref name="amount"/> to <paramref name="address"/>,
    /// then fund it (input selection + fee calc) via fundrawtransaction. Returns the
    /// fee in BLZ, or null if it can't be estimated (caller shows a rate fallback).</summary>
    public Task<decimal?> EstimateSendFeeAsync(string address, decimal amount, bool subtractFeeFromAmount = false)
        => EstimateSendFeeAsync(wallet: null, address, amount, subtractFeeFromAmount);

    /// <summary><see cref="EstimateSendFeeAsync(string, decimal, bool)"/> against exactly
    /// <paramref name="wallet"/> when one is named (null = the active wallet).</summary>
    private async Task<decimal?> EstimateSendFeeAsync(string? wallet, string address, decimal amount, bool subtractFeeFromAmount)
    {
        try
        {
            var outputs = new Dictionary<string, decimal> { [address] = amount };
            var raw = await CallRpcMethodAsync<string>("createrawtransaction", new object[0], outputs);
            if (string.IsNullOrEmpty(raw)) return null;
            // For a "Send Max" the output IS the whole balance, so fund it with
            // subtractFeeFromOutputs (the fee comes out of output 0) — otherwise
            // fundrawtransaction can't add a fee on top and reports insufficient funds.
            var funded = subtractFeeFromAmount
                ? await FundDryRunAsync(wallet, raw, new { subtractFeeFromOutputs = new[] { 0 } })
                : await FundDryRunAsync(wallet, raw);
            return funded?.Fee;
        }
        // Held because a wallet switch is unacknowledged: that is not "the fee is unknown". It used
        // to be swallowed with every other failure, so the review showed no fee and gave no reason
        // (audit 2026-11-09).
        catch (WalletSwitchPendingException) { throw; }
        catch
        {
            return null;   // best-effort — funding can fail (e.g. insufficient funds)
        }
    }

    public async Task<NetworkInfo?> GetNetworkInfoAsync()
    {
        return await CallRpcMethodAsync<NetworkInfo>("getnetworkinfo");
    }

    public async Task<List<PeerSummary>> GetPeersAsync()
    {
        var peers = await CallRpcMethodAsync<List<PeerInfo>>("getpeerinfo");
        return peers?
            .Where(p => !string.IsNullOrEmpty(p.Addr))
            .Select(p => new PeerSummary(p.Addr!, string.IsNullOrWhiteSpace(p.Subver) ? "unknown" : p.Subver!,
                                         p.SyncedHeaders, p.PresyncedHeaders, p.StartingHeight))
            .ToList() ?? new List<PeerSummary>();
    }

    public async Task<BlockchainInfo?> GetBlockchainInfoAsync()
    {
        return await CallRpcMethodAsync<BlockchainInfo>("getblockchaininfo");
    }

    /// <summary>Lightweight daemon-reachability probe used by the pages to render a
    /// shared offline panel. Returns null when the daemon answers, or a ready-to-show
    /// error message (matching the Dashboard's wording) when it can't be reached.
    /// getblockchaininfo needs no wallet, so this works even before a wallet loads.</summary>
    public async Task<string?> CheckConnectionAsync()
    {
        try
        {
            await GetBlockchainInfoAsync();
            return null;
        }
        catch (RpcException ex) when (ex.Code == -28)
        {
            // Daemon is up but still warming up (loading block index / verifying).
            return $"The Blazecoin daemon is starting up — {ex.Message}. This can take a minute or two on launch; click Retry shortly.";
        }
        catch (TimeoutException)
        {
            return "The Blazecoin daemon isn't responding (request timed out). Make sure it's running, then click Retry.";
        }
        catch (DaemonBusyException)
        {
            // MUST come before the HttpRequestException arm below (it derives from it).
            // The daemon is up and almost certainly at the chain tip — saying "offline"
            // here is both wrong and alarming, and it is what made a busy payout daemon
            // look like a dropped connection.
            return "The Blazecoin daemon is busy — every RPC worker is in use, which usually means it's still catching up after a restart. It's running; this normally clears within a few minutes. Click Retry.";
        }
        catch (RpcNotSentException ex)
        {
            // MUST come before the HttpRequestException arm below (it derives from it). The
            // request was stopped inside the app and its message says why and what to do; the
            // "offline ... correct port" wording around it would not be true (review of 2026-12-23).
            return ex.Message;
        }
        catch (HttpRequestException ex)
        {
            return $"The Blazecoin daemon appears to be offline. {ex.Message} Make sure the daemon is running on the correct port, then click Retry.";
        }
        catch (Exception ex)
        {
            return $"Couldn't reach the Blazecoin daemon: {ex.Message}";
        }
    }

    public async Task<List<string>> ListWalletsAsync()
    {
        return await CallRpcMethodAsync<List<string>>("listwallets") ?? new List<string>();
    }

    /// <summary>Where the node writes its debug log (<c>getrpcinfo</c> → <c>logpath</c>): the one
    /// place the node itself says which folder it is running in. Null ONLY when the node answered
    /// and its answer names no log file. A question it did not answer (busy, starting, unreachable,
    /// an RPC error) throws, as any other call does: this used to read as null too, and null lets
    /// a wallet folder be deleted on the window's word alone (review of 2026-12-23).</summary>
    public async Task<string?> GetLogPathAsync(CancellationToken ct = default)
    {
        // The token is passed on (second review of 2026-12-23: it was accepted and ignored).
        var info = await CallRpcAtAsync<JsonElement>(_rpcUrl, "getrpcinfo", DefaultRpcTimeout, ct, []);
        return info.ValueKind == JsonValueKind.Object && info.TryGetProperty("logpath", out var path) && path.ValueKind == JsonValueKind.String
            ? path.GetString()
            : null;
    }

    public async Task<List<string>> ListWalletDirAsync()
    {
        var result = await CallRpcMethodAsync<WalletDirResult>("listwalletdir");
        return result?.Wallets?.Select(w => w.Name).Where(n => n != null).Cast<string>().ToList() ?? new List<string>();
    }

    public async Task LoadWalletAsync(string name)
    {
        await CallRpcMethodAsync<LoadWalletResult>("loadwallet", name);
    }

    public async Task UnloadWalletAsync(string name)
    {
        // unloadwallet takes the target wallet name as an argument, so it goes
        // to the BASE endpoint (not /wallet/<active>) — we may be unloading a
        // wallet other than the active one. The call returns only after the
        // daemon has flushed and released the wallet's files, so a caller can
        // safely delete the wallet directory immediately afterwards.
        await CallRpcMethodAsync<object?>("unloadwallet", name);
    }

    public async Task BackupWalletAsync(string destination, string? walletName = null)
    {
        // backupwallet is wallet-scoped — it acts on the wallet hit by the
        // RPC endpoint URL. When the user has multiple wallets loaded we
        // need to route the call to the right one via /wallet/<name>.
        var url = string.IsNullOrEmpty(walletName) ? _rpcUrl : $"{_rpcUrl.TrimEnd('/')}/wallet/{Uri.EscapeDataString(walletName)}";
        await CallRpcAtAsync<object?>(url, "backupwallet", destination);
    }

    // Loading a legacy wallet (restorewallet) or converting it (migratewallet)
    // triggers a FULL-chain rescan. Measured ~40 min for a 31,658-tx wallet on
    // the 4M-block chain, so the old 10-min cap timed out mid-restore (the daemon
    // kept working server-side, but the GUI threw a spurious timeout error and
    // never reached migrate). 2h comfortably covers a large, history-heavy wallet.
    private static readonly TimeSpan LongWalletOpTimeout = TimeSpan.FromHours(2);

    public async Task RestoreWalletAsync(string name, string backupFile)
    {
        await CallRpcAtAsync<LoadWalletResult>(_rpcUrl, "restorewallet", LongWalletOpTimeout, name, backupFile);
    }

    public async Task MigrateWalletAsync(string name, string? passphrase = null)
    {
        var timeout = LongWalletOpTimeout;
        if (string.IsNullOrEmpty(passphrase))
            await CallRpcAtAsync<object?>(_rpcUrl, "migratewallet", timeout, name);
        else
            await CallRpcAtAsync<object?>(_rpcUrl, "migratewallet", timeout, name, passphrase);
    }

    public async Task<Mining.BlockTemplate?> GetBlockTemplateAsync()
    {
        // The "rules" array tells the daemon what soft-fork rules the caller
        // understands. We pass "segwit" so Core 28 accepts the request even
        // though Blazecoin V2's SegwitHeight is NEVER_ACTIVE — Core insists
        // callers acknowledge segwit before serving any template.
        var request = new { rules = new[] { "segwit" } };
        return await CallRpcMethodAsync<Mining.BlockTemplate>("getblocktemplate", request);
    }

    public async Task<string?> SubmitBlockAsync(string hexBlock)
    {
        // submitblock returns null/empty on success, or a string error code
        // ("rejected", "high-hash", "bad-txns-*", "duplicate", etc.).
        return await CallRpcMethodAsync<string>("submitblock", hexBlock);
    }

    private class WalletDirResult
    {
        public List<WalletDirEntry>? Wallets { get; set; }
    }

    private class WalletDirEntry
    {
        public string? Name { get; set; }
    }

    public async Task CreateWalletAsync(string name)
    {
        // Node endpoint on purpose: on a fresh install nothing is active to scope to, and the
        // call creates rather than targets a wallet. Core 28 makes a descriptor wallet and loads it.
        await CallRpcAtAsync<LoadWalletResult>(_rpcUrl, "createwallet", LongWalletOpTimeout, name);
    }

    private class LoadWalletResult
    {
        public string? Name { get; set; }
        public string? Warning { get; set; }
    }

    private class PeerInfo
    {
        public string? Addr { get; set; }
        public string? Subver { get; set; }
        // Sync signals. During Core's headers PRESYNC (its first pass over a fresh chain) getblockchaininfo
        // still reports headers=0 — only these per-peer fields move (2026-09-24, Intel Mac first run).
        public int StartingHeight { get; set; } = -1;
        [System.Text.Json.Serialization.JsonPropertyName("synced_headers")] public int SyncedHeaders { get; set; } = -1;
        [System.Text.Json.Serialization.JsonPropertyName("presynced_headers")] public int PresyncedHeaders { get; set; } = -1;
    }
}

public class RpcResponse<T>
{
    public T? Result { get; set; }
    public RpcError? Error { get; set; }
    public int Id { get; set; }
}

public class RpcError
{
    public int Code { get; set; }
    public string? Message { get; set; }
}

public class WalletInfo
{
    public string? WalletName { get; set; }
    public int WalletVersion { get; set; }
    public decimal Balance { get; set; }
    public decimal UnconfirmedBalance { get; set; }
    public decimal ImmatureBalance { get; set; }
    public int TxCount { get; set; }

    // getwalletinfo includes unlocked_until only when the wallet is encrypted:
    // null = not encrypted; 0 = encrypted & locked; >0 = unix time it stays
    // unlocked until.
    [System.Text.Json.Serialization.JsonPropertyName("unlocked_until")]
    public long? UnlockedUntil { get; set; }
}

public class Balance
{
    public decimal Total { get; set; }
    public decimal Confirmed { get; set; }
    public decimal Unconfirmed { get; set; }
}

/// <summary>Result of getbalances — the "mine" breakdown: trusted (spendable),
/// untrusted_pending (unconfirmed), and immature (coinbase below maturity).</summary>
public class WalletBalances
{
    public BalanceMine? Mine { get; set; }
}

public class BalanceMine
{
    public decimal Trusted { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("untrusted_pending")]
    public decimal UntrustedPending { get; set; }
    public decimal Immature { get; set; }
}

public class Transaction
{
    public string? Address { get; set; }
    public string? Category { get; set; }
    public decimal Amount { get; set; }
    // Only present on "send" rows in listtransactions (negative = fee paid);
    // 0 for receive/generate. Maps from the JSON "fee" field.
    public decimal Fee { get; set; }
    public int Confirmations { get; set; }
    public string? TxId { get; set; }
    public long Time { get; set; }
    // Block the tx landed in (listtransactions "blockheight"); 0 when unconfirmed.
    public int BlockHeight { get; set; }
}

/// <summary>Result of fundrawtransaction — used to read the computed fee for the
/// Send-page estimate (no broadcast).</summary>
public class FundRawResult
{
    public string? Hex { get; set; }
    public decimal Fee { get; set; }
}

// validateaddress result. Web JSON defaults are case-insensitive, so "isvalid"
// maps to IsValid without an explicit attribute.
public class ValidateAddressResult
{
    public bool IsValid { get; set; }
    public string? Address { get; set; }
}

public class NetworkInfo
{
    public int Version { get; set; }
    public string? SubVersion { get; set; }
    public int ProtocolVersion { get; set; }
    public int Connections { get; set; }
    public List<LocalAddress>? LocalAddresses { get; set; }
}

public class LocalAddress
{
    public string? Address { get; set; }
    public int Port { get; set; }
}

/// <summary>One getpeerinfo row. The three heights are -1 when unknown: <c>StartingHeight</c> is the
/// peer's tip when it connected (a cheap network-tip estimate), <c>SyncedHeaders</c> what it has served
/// us, <c>PresyncedHeaders</c> how far Core's headers presync has got with it.</summary>
public record PeerSummary(string Address, string SubVersion, int SyncedHeaders = -1, int PresyncedHeaders = -1, int StartingHeight = -1);

public class BlockchainInfo
{
    public string? Chain { get; set; }
    public int Blocks { get; set; }
    public int Headers { get; set; }
    public string? BestBlockHash { get; set; }
    public decimal Difficulty { get; set; }
    public long MedianTime { get; set; }
    public decimal VerificationProgress { get; set; }
    public bool InitialBlockDownload { get; set; }
}
