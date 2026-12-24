namespace BlazecoinWallet.Lite;

/// <summary>
/// Setting, changing and removing the app-lock PIN. The PIN guards the recovery phrase in an open
/// session, so it is changed only past the same second look as the phrase itself (bug-bounty
/// report 2026-12-19: the Settings card replaced or removed it without asking for anything, and
/// whoever held the unlocked phone then read the phrase with a PIN of their own).
/// </summary>
public interface IPinChanger
{
    /// <summary>What has to be answered first: the wallet password where there is one, else the
    /// current PIN, else nothing (a first PIN).</summary>
    Task<RevealChallenge> ChallengeAsync();

    /// <summary>Sets or replaces the PIN. Nothing changes unless the result says passed.</summary>
    Task<SecondLookResult> SetAsync(string? answer, string newPin);

    /// <summary>Removes the PIN. Nothing changes unless the result says passed.</summary>
    Task<SecondLookResult> RemoveAsync(string? answer);
}

public sealed class PinChanger(IPinLock pin, ISecondLook look) : IPinChanger
{
    public const int MinLength = 4;

    public Task<RevealChallenge> ChallengeAsync() => look.ChallengeAsync();

    public async Task<SecondLookResult> SetAsync(string? answer, string newPin)
    {
        // Before the question, so a typo in the new PIN costs no try at the old one.
        if (newPin.Length < MinLength) return new(false, $"Use at least {MinLength} digits.");
        var asked = await look.PassAsync(answer);
        if (asked.Passed) pin.Set(newPin);
        return asked;
    }

    public async Task<SecondLookResult> RemoveAsync(string? answer)
    {
        var asked = await look.PassAsync(answer);
        if (asked.Passed) pin.Clear();
        return asked;
    }
}
