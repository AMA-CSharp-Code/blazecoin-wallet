namespace BlazecoinWallet.Lite;

/// <summary>
/// The coins a payment watcher has already seen in its session, so that none is announced twice
/// (bug-bounty report 2026-12-23). The watcher used to know only the coins of its LATEST poll: a
/// poll that came back without a coin forgot it, and the next poll that listed it announced it
/// again as a new payment — every coin in the wallet, after one empty answer.
/// <para>It only ever grows: a coin that was seen stays seen, whatever a later poll lists. And it
/// is bounded, because the rows come from a gateway: at <see cref="Capacity"/> nothing more is
/// taken in, and a coin that cannot be remembered is not announced either (it would be announced
/// again on every poll). A watcher that falls silent misses a toast; one that forgets repeats a
/// payment that was never made twice.</para>
/// Not thread-safe: the watcher uses it under its own gate.
/// </summary>
internal sealed class SeenOutpoints
{
    /// <summary>Far more coins than a wallet of two hundred addresses holds; a few megabytes at the worst.</summary>
    public const int DefaultCapacity = 50_000;

    private readonly HashSet<string> _outpoints = new(StringComparer.OrdinalIgnoreCase);

    public SeenOutpoints(int capacity = DefaultCapacity)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        Capacity = capacity;
    }

    public int Capacity { get; }

    public int Count => _outpoints.Count;

    public bool Contains(string outpoint) => _outpoints.Contains(outpoint);

    /// <summary>Remembers the outpoints, as many as there is room for. True when every one of
    /// them is remembered afterwards; false when the memory was full before the last.</summary>
    public bool TryAddAll(IEnumerable<string> outpoints)
    {
        var all = true;
        foreach (var outpoint in outpoints)
        {
            if (_outpoints.Contains(outpoint)) continue;
            if (_outpoints.Count >= Capacity) { all = false; continue; }
            _outpoints.Add(outpoint);
        }
        return all;
    }
}
