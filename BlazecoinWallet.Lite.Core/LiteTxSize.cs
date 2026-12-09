using BlazecoinWallet.Core.Services;

namespace BlazecoinWallet.Lite;

/// <summary>What a "send everything" can move in ONE transaction, and what has to wait for the next.</summary>
/// <param name="Sendable">Satoshis one transaction can carry (the largest coins that fit).</param>
/// <param name="LeftBehind">Spendable satoshis that do not fit that transaction. Zero for most wallets.</param>
public sealed record LiteMaxSend(long Sendable, long LeftBehind);

/// <summary>
/// The room in ONE standard transaction, counted in input bytes (bug-bounty report 2026-11-30). The builder refused
/// more than 26 post-quantum inputs, rightly: a BQ… input is 3,782 bytes and a transaction above 100,000 bytes is
/// not relayed. But the coins were picked with no thought for size, so a wallet holding 27 or more BQ… coins could
/// never "send everything", and an amount that needed the 27th failed too.
/// <para>One object holds the rule, for the review screen's preview (<see cref="LiteTxSize.Fit"/>) and for the
/// pick that is signed (<c>ReadPathVerification.ProveSpendableAsync</c>): the two used to carry a copy each
/// (design review 2026-11-30). The sizes are the desktop wallet's (<see cref="TransactionSizes"/>), not a second
/// set kept here.</para>
/// </summary>
public sealed class TransactionRoom
{
    /// <summary>What the inputs of one transaction may add up to. The 1,000 bytes kept back cover the version,
    /// counts, lock time and both outputs many times over, and a byte or two of slack per signature. It admits
    /// exactly 26 post-quantum inputs, or 668 legacy ones; the same budget the desktop's consolidation batches use.</summary>
    public const int InputBudget = TransactionSizes.MaxStandardTx - 1_000;

    private readonly int _budget;

    /// <param name="inputBudget">Bytes of inputs allowed; <see cref="int.MaxValue"/> for a pick with no limit.</param>
    public TransactionRoom(int inputBudget = InputBudget) => _budget = inputBudget;

    /// <summary>A room with no limit: for a pick that is not built into one wallet transaction as it stands.</summary>
    public static TransactionRoom Unlimited() => new(int.MaxValue);

    /// <summary>Input bytes already taken.</summary>
    public int Used { get; private set; }

    public static int InputBytes(string address) =>
        BlazecoinAddress.IsPostQuantum(address) ? TransactionSizes.PostQuantumInput : TransactionSizes.LegacyInput;

    /// <summary>Whether a coin on <paramref name="address"/> still fits, counting <paramref name="pendingBytes"/>
    /// that are spoken for but not yet taken (coins still being checked).</summary>
    public bool HasRoomFor(string address, int pendingBytes = 0) => (long)Used + pendingBytes + InputBytes(address) <= _budget;

    /// <summary>Takes the room for one coin. Call only after <see cref="HasRoomFor"/> said yes.</summary>
    public void Take(string address) => Used += InputBytes(address);
}

/// <summary>What fits one transaction, worked out from a list of coins (the review screen's preview).</summary>
internal static class LiteTxSize
{
    /// <summary>Largest first into one transaction: what fits, and what is left for the next send.</summary>
    public static LiteMaxSend Fit(IEnumerable<(string Address, long Satoshis)> coins, TransactionRoom? room = null)
    {
        room ??= new TransactionRoom();
        long sendable = 0, left = 0;
        foreach (var (address, satoshis) in coins.OrderByDescending(c => c.Satoshis))
        {
            if (!room.HasRoomFor(address)) { left += satoshis; continue; }
            room.Take(address);
            sendable += satoshis;
        }
        return new LiteMaxSend(sendable, left);
    }
}
