namespace BlazecoinWallet.Core.Services.Send;

/// <summary>What a second look at the balance says about a "Send Max" that is about to go out.</summary>
public enum SendMaxRecheckOutcome
{
    /// <summary>The balance is the one reviewed: send it.</summary>
    Unchanged,
    /// <summary>The balance is different now: send nothing, show the new amount and ask again.</summary>
    Changed,
    /// <summary>Nothing is spendable any more: send nothing and say so.</summary>
    NothingToSend,
}

/// <summary>
/// The decision the Send page makes when Confirm is pressed on a "Send Max" (bug-bounty report 2026-11-30): the
/// review promised an empty wallet from the balance read when Send Max was pressed, and coins that arrived before
/// Confirm stayed behind. The page reads the balance again and asks this what to do with it.
/// <para>It lived in the page's code at first, where nothing could test it (design review 2026-11-30); the page now
/// only reads the balance, shows what this says, and sends or does not.</para>
/// </summary>
/// <param name="Outcome">What to do.</param>
/// <param name="Amount">The amount to review and send now: the new balance when it changed, the reviewed one otherwise.</param>
public sealed record SendMaxRecheck(SendMaxRecheckOutcome Outcome, decimal Amount)
{
    public const string NothingToSendMessage = "No spendable balance to send.";

    public static SendMaxRecheck Of(decimal reviewed, decimal spendableNow) =>
        spendableNow == reviewed ? new(SendMaxRecheckOutcome.Unchanged, reviewed)
        : spendableNow <= 0m ? new(SendMaxRecheckOutcome.NothingToSend, 0m)
        : new(SendMaxRecheckOutcome.Changed, spendableNow);

    /// <summary>What the review says when the balance changed; the two amounts as the page formats them.</summary>
    public static string ChangedMessage(string was, string now) =>
        $"Your spendable balance changed since you reviewed this payment: it was {was} and is now {now}. Nothing was sent. Check the new amount and confirm again.";
}
