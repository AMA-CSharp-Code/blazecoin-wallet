namespace BlazecoinWallet.Lite;

/// <param name="Passed">The answer was right, or there was nothing to ask.</param>
/// <param name="Error">Why it did not pass, in the words to show.</param>
/// <param name="WalletLocked">This answer was one too many and the wallet was locked.</param>
public sealed record SecondLookResult(bool Passed, string? Error = null, bool WalletLocked = false);

/// <summary>
/// "Is it still you?", asked in an open session before something that cannot be taken back. One
/// question and one guessing limit for everything that needs it: showing the recovery phrase
/// (<see cref="SecretRevealGate"/>) and changing the PIN that guards it (<see cref="PinChanger"/>).
/// </summary>
public interface ISecondLook
{
    /// <summary>What this wallet can ask for right now.</summary>
    Task<RevealChallenge> ChallengeAsync();

    /// <summary>Puts <paramref name="answer"/> to the current challenge. A wrong one counts against
    /// the limit the app-lock PIN gate shares (<see cref="AttemptLimiter"/>): one too many locks the
    /// wallet, where it can lock, and no answer is taken until the wait is served.</summary>
    Task<SecondLookResult> PassAsync(string? answer);
}

/// <summary>The one rule every head shares: the wallet password where there is one, otherwise the
/// app-lock PIN where one is set, otherwise nothing.</summary>
/// <param name="attempts">The guessing limit shared with the PIN gate.</param>
/// <param name="locker">What locks the wallet when the limit trips; null (or one that cannot lock) → the wait alone.</param>
public sealed class SecondLook(IPinLock pin, IWalletPassword? password, AttemptLimiter attempts, IWalletLocker? locker = null) : ISecondLook
{
    // One answer at a time: several sent at once would all pass the wait check before the first
    // miss was counted.
    private readonly SemaphoreSlim _one = new(1, 1);

    public async Task<RevealChallenge> ChallengeAsync()
    {
        if (password != null && await password.IsSetAsync()) return RevealChallenge.Password;
        return pin.IsSet ? RevealChallenge.Pin : RevealChallenge.None;
    }

    private async Task<bool> IsRightAsync(RevealChallenge challenge, string? answer) => challenge switch
    {
        RevealChallenge.None => true,
        RevealChallenge.Password => !string.IsNullOrEmpty(answer) && await password!.CheckAsync(answer),
        RevealChallenge.Pin => !string.IsNullOrEmpty(answer) && pin.Verify(answer),
        _ => false,
    };

    public async Task<SecondLookResult> PassAsync(string? answer)
    {
        await _one.WaitAsync();
        try
        {
            if (attempts.Wait is { } wait) return new(false, AttemptLimiter.WaitMessage(wait));

            var challenge = await ChallengeAsync();
            if (await IsRightAsync(challenge, answer))
            {
                // Only an answer clears the count; "nothing to ask" is not one.
                if (challenge != RevealChallenge.None) attempts.Reset();
                return new(true);
            }

            if (!attempts.Miss())
                return new(false, challenge == RevealChallenge.Password ? "That password is not right." : "That PIN is not right.");

            // Guessing: lock the wallet, as leaving it idle would, where this head can.
            var locked = locker is { CanLock: true };
            if (locked) await locker!.LockAsync();
            return new(false, attempts.TripMessage, locked);
        }
        finally { _one.Release(); }
    }
}
