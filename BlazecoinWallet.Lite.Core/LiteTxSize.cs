using BlazecoinWallet.Core.Services;

namespace BlazecoinWallet.Lite;

/// <summary>What a "send everything" can move in ONE transaction, and what has to wait for the next.</summary>
/// <param name="Sendable">Satoshis one transaction can carry (the largest coins that fit).</param>
/// <param name="LeftBehind">Spendable satoshis that do not fit that transaction. Zero for most wallets.</param>
public sealed record LiteMaxSend(long Sendable, long LeftBehind)
{
    /// <summary>Everything the wallet can spend right now, in this transaction or a later one.</summary>
    public long Spendable => Satoshis.Add(Sendable, LeftBehind);

    /// <summary>True when the coins of at least one address could not be read: the figures are what WAS read
    /// and may be short, so they are no ground for "send everything" (review of 2026-12-23).</summary>
    public bool Incomplete { get; init; }
}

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

    /// <summary>The most legacy coins of the wallet's own (compressed) keys one transaction has room for: 668.</summary>
    public const int MostLegacyInputs = InputBudget / TransactionSizes.LegacyInput;

    /// <summary>The most post-quantum coins one transaction has room for: 26.</summary>
    public const int MostPostQuantumInputs = InputBudget / TransactionSizes.PostQuantumInput;

    private readonly int _budget;
    private readonly int _legacyInputBytes;

    /// <param name="inputBudget">Bytes of inputs allowed; <see cref="int.MaxValue"/> for a pick with no limit.</param>
    /// <param name="legacyInputBytes">What one legacy input takes in this transaction. The wallet's own keys are
    /// compressed; an imported key may not be (<see cref="ForLegacyKey"/>).</param>
    public TransactionRoom(int inputBudget = InputBudget, int legacyInputBytes = TransactionSizes.LegacyInput)
    {
        _budget = inputBudget;
        _legacyInputBytes = legacyInputBytes;
    }

    /// <summary>A room with no limit: for a pick that is not built into one wallet transaction as it stands.</summary>
    public static TransactionRoom Unlimited() => new(int.MaxValue);

    /// <summary>The room for a transaction that spends the coins of ONE imported legacy key (the old-key sweep;
    /// bug-bounty report 2026-12-23). A 2014 paper wallet may hold an uncompressed key, whose inputs are 180
    /// bytes, not 148: 550 of them fit where 668 of a compressed key's do, so the room has to know which it is.</summary>
    public static TransactionRoom ForLegacyKey(bool compressed) =>
        new(InputBudget, compressed ? TransactionSizes.LegacyInput : TransactionSizes.LegacyUncompressedInput);

    /// <summary>Input bytes already taken.</summary>
    public int Used { get; private set; }

    /// <summary>What an input of the wallet's own takes: its legacy keys are compressed.</summary>
    public static int InputBytes(string address) =>
        BlazecoinAddress.IsPostQuantum(address) ? TransactionSizes.PostQuantumInput : TransactionSizes.LegacyInput;

    /// <summary>What a coin on <paramref name="address"/> takes in THIS transaction.</summary>
    public int InputBytesHere(string address) =>
        BlazecoinAddress.IsPostQuantum(address) ? TransactionSizes.PostQuantumInput : _legacyInputBytes;

    /// <summary>Whether a coin on <paramref name="address"/> still fits, counting <paramref name="pendingBytes"/>
    /// that are spoken for but not yet taken (coins still being checked).</summary>
    public bool HasRoomFor(string address, int pendingBytes = 0) => (long)Used + pendingBytes + InputBytesHere(address) <= _budget;

    /// <summary>Takes the room for one coin. Call only after <see cref="HasRoomFor"/> said yes.</summary>
    public void Take(string address) => Used += InputBytesHere(address);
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
            if (!room.HasRoomFor(address)) { left = Satoshis.Add(left, satoshis); continue; }
            room.Take(address);
            sendable = Satoshis.Add(sendable, satoshis);
        }
        return new LiteMaxSend(sendable, left);
    }
}
