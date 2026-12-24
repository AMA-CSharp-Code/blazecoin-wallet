using NBitcoin;

namespace BlazecoinWallet.Lite.Data;

/// <summary>What one batch of raw headers added to a run of verified ones: the run's new top, why it
/// stopped short (null when every header was taken), and whether what stopped it was a block that
/// is not the shipped anchor at its height.</summary>
internal readonly record struct RunStep(HeaderCheckpoint Tip, string? Error, bool ContradictsShippedAnchor);

/// <summary>
/// Verifies raw headers on top of a verified block and appends what passes to a run that is not
/// committed yet. One job, used the same way for a forward run and for a chain offered in place
/// of the wallet's newest blocks: every header passes <see cref="HeaderChainValidator"/> (link,
/// date, difficulty, proof of work) AND, at a height the shipped anchor table covers, is the
/// shipped block. The second rule is the report's (bug-bounty report 2026-12-23): the validator
/// alone proves work on top of SOME block, and a chain fed forward from below the shipped
/// anchors was taken over them — the wallet then held a gateway's block at an anchor height and
/// called the shipped anchor's own block off-chain.
/// </summary>
internal sealed class HeaderRunVerifier(Network network, HeaderAnchors shipped, Func<DateTimeOffset> clock)
{
    /// <summary>Headers verified per slice before the work yields to the host. On the
    /// single-threaded browser WASM runtime a whole 250-header batch of scrypt work would
    /// otherwise run as one uninterruptible chunk; slicing + a real timer yield between
    /// slices keeps the UI painting and input live during the first catch-up
    /// (the 2026-08-17 "first reload freezes ~2–3 min" finding).</summary>
    private const int VerifySlice = 50;

    /// <summary>A genuine event-loop yield. <c>Task.Yield()</c> does NOT return control to the
    /// browser on WASM (it just re-queues on the same synchronization context), whereas a
    /// 1 ms <c>Task.Delay</c> goes through a real timer and lets the renderer run.</summary>
    private static Task YieldToHostAsync(CancellationToken ct) => Task.Delay(1, ct);

    /// <summary>
    /// Extends <paramref name="from"/> by <paramref name="rawHeaders"/>, in slices, adding each
    /// verified header to <paramref name="run"/>. Stops at the first header that fails — the run
    /// keeps what came before it — and at a header that contradicts a shipped anchor, which is
    /// reported apart: the caller drops the whole run for that, not just its tail.
    /// </summary>
    public async Task<RunStep> ExtendAsync(HeaderCheckpoint from, IReadOnlyList<string> rawHeaders,
        List<HeaderCheckpoint> run, CancellationToken ct)
    {
        var tip = from;
        string? error = null;
        var contradicted = false;

        void Take(HeaderCheckpoint verified)
        {
            if (contradicted) return;   // nothing that builds on the contradicting block is looked at
            if (shipped.Contradicts(verified.Height, verified.Hash)) { contradicted = true; return; }
            run.Add(verified);
            tip = verified;
        }

        for (var offset = 0; offset < rawHeaders.Count && error == null && !contradicted; offset += VerifySlice)
        {
            var slice = rawHeaders.Skip(offset).Take(VerifySlice).ToList();
            (_, error) = HeaderChainValidator.Extend(tip, slice, network, Take, clock());
            await YieldToHostAsync(ct);
        }

        return contradicted
            ? new(tip, $"Header at height {tip.Height + 1} is not the block this app ships for that height.", true)
            : new(tip, error, false);
    }
}
