namespace BlazecoinWallet.Lite;

/// <summary>What has to be entered again in an open session before a recovery phrase is shown or
/// the PIN is changed (<see cref="ISecondLook"/>).</summary>
public enum RevealChallenge
{
    /// <summary>Nothing to ask: this wallet has neither a password nor a PIN.</summary>
    None,
    /// <summary>The app-lock PIN.</summary>
    Pin,
    /// <summary>The wallet password the keys are encrypted under (the web wallet).</summary>
    Password,
}

/// <summary>
/// The second look before a recovery phrase goes on screen.
/// <para>Why (bug-bounty report 2026-11-09): on the backup page one click on "Show my recovery
/// phrase" printed all twelve words to whoever was holding an unlocked wallet — a phone handed
/// over, a browser left open — even where the wallet had a password. Sending coins from an open
/// session at least leaves a transaction to see; a copied phrase leaves nothing, and is the
/// whole wallet for good. So the page asks for the password (or the PIN) each time the phrase
/// is to be shown, where there is one to ask for.</para>
/// </summary>
public interface ISecretRevealGate
{
    /// <summary>What this wallet can ask for right now.</summary>
    Task<RevealChallenge> ChallengeAsync();

    /// <summary>
    /// The phrase itself — and the ONLY way a page gets it (audit 2026-11-09: the page used to
    /// hold the words from the moment it opened, behind a flag). Given when
    /// <paramref name="answer"/> is right for the current challenge, or at once when there is
    /// nothing to ask; otherwise why not. A wrong answer counts against the attempt limit the
    /// app-lock PIN gate shares (<see cref="AttemptLimiter"/>): one too many locks the wallet,
    /// where it can lock, and no answer is taken for the next thirty seconds.
    /// </summary>
    Task<RevealOutcome> RevealAsync(string? answer);
}

/// <param name="Phrase">The recovery phrase; null when it was not given.</param>
/// <param name="Error">Why not, in the words to show.</param>
/// <param name="WalletLocked">True when this answer was one too many and the wallet was locked.</param>
public sealed record RevealOutcome(string? Phrase, string? Error, bool WalletLocked = false);

/// <summary>A head whose keys are encrypted at rest under a wallet password (the web wallet's
/// vault). Heads without one do not register this.</summary>
public interface IWalletPassword
{
    /// <summary>True when a password protects this wallet.</summary>
    Task<bool> IsSetAsync();

    /// <summary>True when <paramref name="password"/> is that password. Changes nothing.</summary>
    Task<bool> CheckAsync(string password);
}

/// <summary>The phrase, behind the second look (<see cref="SecondLook"/>).</summary>
/// <param name="look">What is asked first.</param>
/// <param name="phrase">Where the phrase comes from once the look is passed (the wallet service).</param>
public sealed class SecretRevealGate(ISecondLook look, Func<Task<string>> phrase) : ISecretRevealGate
{
    public Task<RevealChallenge> ChallengeAsync() => look.ChallengeAsync();

    public async Task<RevealOutcome> RevealAsync(string? answer)
    {
        var asked = await look.PassAsync(answer);
        return asked.Passed ? new(await phrase(), null) : new(null, asked.Error, asked.WalletLocked);
    }
}
