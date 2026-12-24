namespace BlazecoinWallet.Lite.Data;

/// <param name="Answered">False when the source was unreachable, answered with an error, or its
/// answer could not be read to the end. That says nothing about the address's coins.</param>
/// <param name="Coins">The coins listed. Empty with <paramref name="Answered"/> true: the address
/// holds none. Always empty when not answered: part of a listing is not the listing.</param>
public sealed record UtxoLookup(bool Answered, IReadOnlyList<LiteChainUtxo> Coins)
{
    /// <summary>The read failed: no word on the address's coins either way.</summary>
    public static readonly UtxoLookup NotAnswered = new(false, []);

    /// <summary>The source did not answer because it is being asked too fast (HTTP 429). Asking
    /// again at once would be refused too; asking later is expected to work (second review of
    /// 2026-12-23).</summary>
    public bool SlowDown { get; init; }

    /// <summary>How long the source asked to be left alone, when it said (Retry-After).</summary>
    public TimeSpan? RetryAfter { get; init; }
}

/// <summary><see cref="IChainReader.GetUtxosAsync"/> for a caller that must tell "holds no coins" from
/// "could not be read", which that method answers alike (an empty list). The wallet's own coin
/// read is such a caller (bug-bounty report 2026-12-23): one failed read looked like every coin
/// leaving, so the next good read announced them all as received, and a coin this session had
/// just spent was taken to be gone from the gateway's view.</summary>
public interface IUtxoLookup
{
    Task<UtxoLookup> LookUpUtxosAsync(string address, CancellationToken ct = default);
}
