using BlazecoinWallet.Lite.Data;

namespace BlazecoinWallet.Lite;

/// <summary>
/// What becomes of the wallet's proofs when blocks of its verified chain are replaced (review of
/// 2026-12-23). A proof says "this is in THAT block". When a reorganisation was followed, the header
/// index forgot the orphaned blocks, but the results proven in them stayed: in the check queue for
/// the session and in the remembered coins beyond it. A payment in a block that was then orphaned
/// and double-spent went on being counted and announced for as long as a gateway listed it (a send
/// failed, because a send proves its coins again).
/// <para>This joins the three parts and is all the joining there is: the chain says how far up its
/// blocks are still the ones the wallet had (<see cref="HeaderChainSync.BlocksReplaced"/>), the
/// ledger forgets the coins proven above that, and the queue forgets every result that is not a
/// coin the ledger still vouches for — coins above it, coins whose block is not known, and received
/// history rows, whose block the queue was never told. Those are checked again against the chain
/// as it now is, or never count again. The remembered set on disk needs no step of its own: it is
/// bound to a block (<see cref="VerifiedCoinLedger.RestOn"/>).</para>
/// </summary>
internal static class ProofsOfReplacedBlocks
{
    /// <summary>The queue's key for a coin is this prefix and the ledger's identity of it
    /// (<see cref="ReadPathVerification.CoinKey"/>).</summary>
    private const string CoinPrefix = "c:";

    /// <summary>Makes <paramref name="ledger"/> and <paramref name="checks"/> follow
    /// <paramref name="chain"/>. Nothing to do without a chain that verifies headers.</summary>
    public static void Follow(HeaderChainSync? chain, VerifiedCoinLedger ledger, ChainCheckQueue? checks)
    {
        if (chain is not { Available: true }) return;
        ledger.RestOn(chain);
        chain.BlocksReplaced += stillSharedUpTo =>
        {
            ledger.ForgetAbove(stillSharedUpTo);
            checks?.Forget(key => !(key.StartsWith(CoinPrefix, StringComparison.Ordinal) && ledger.Knows(key[CoinPrefix.Length..])));
        };
    }
}
