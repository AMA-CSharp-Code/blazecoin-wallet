namespace BlazecoinWallet.Lite.Data;

/// <summary>
/// The most one gateway answer may weigh (bug-bounty report 2026-12-19: a gateway could answer a
/// 25-row question with any number of rows, up to .NET's own limit of 2 GB, and the wallet read
/// them all). The answer is read here, up to the limit; one that is larger fails as a delivery
/// failure (<see cref="HttpRequestException"/>), so <see cref="GatewayFailoverHandler"/>, which sits
/// outside this, asks the next gateway. Reading it here also puts the body, not only the headers,
/// under <see cref="RequestTimeoutHandler"/>'s budget.
/// </summary>
public sealed class ResponseSizeLimitHandler : DelegatingHandler
{
    /// <summary>An ordinary answer. The largest honest one is a raw transaction, at most a whole
    /// block (1 MB) written as hex.</summary>
    public const long DefaultMaxBytes = 4 * 1024 * 1024;

    /// <summary>An answer with no page size: an address's coins, or a coin's ancestry. At about 250
    /// bytes a row this carries more than 100,000 coins.</summary>
    public const long LongListMaxBytes = 32 * 1024 * 1024;

    /// <summary>Set on a request whose honest answer can be longer than the default allows.</summary>
    public static readonly HttpRequestOptionsKey<long> MaxBytes = new("blz.response-max-bytes");

    private readonly long _maxBytes;

    public ResponseSizeLimitHandler(HttpMessageHandler innerHandler, long maxBytes = DefaultMaxBytes) : base(innerHandler)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        _maxBytes = maxBytes;
    }

    private long LimitFor(HttpRequestMessage request) => request.Options.TryGetValue(MaxBytes, out var own) ? own : _maxBytes;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var response = await base.SendAsync(request, ct);
        try
        {
            await response.Content.LoadIntoBufferAsync(LimitFor(request), ct);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }
}
