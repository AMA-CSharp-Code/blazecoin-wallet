namespace BlazecoinWallet.Lite;

/// <summary>
/// The app-lock PIN over a head's own key-value store: salt and PBKDF2 hash, never the PIN. A head
/// supplies only how one entry is read, written and removed.
/// <para>Both halves live in ONE entry, so a PIN is replaced whole or not at all (audit 2026-12-19).
/// They used to be two, written one after the other: an app stopped in between kept the new salt
/// beside the old hash, and no PIN was right after that, at the lock screen or where the PIN is
/// changed. A PIN stored that way is still read, and goes over to one entry when it is next set.</para>
/// </summary>
public abstract class StoredPinLock : IPinLock
{
    private const string Key = "pin", OldSaltKey = "pin_salt", OldHashKey = "pin_hash";

    /// <summary>The entry's text; null or empty when there is none.</summary>
    protected abstract string? Read(string key);
    protected abstract void Write(string key, string value);
    protected abstract void Remove(string key);

    public bool IsSet => !string.IsNullOrEmpty(Read(Key)) || !string.IsNullOrEmpty(Read(OldHashKey));

    public void Set(string pin)
    {
        var (salt, hash) = PinHasher.Hash(pin);
        Write(Key, $"{salt}:{hash}");       // from here on the new PIN is the one
        Remove(OldHashKey);
        Remove(OldSaltKey);
    }

    public bool Verify(string pin)
    {
        var entry = Read(Key);
        if (string.IsNullOrEmpty(entry))
            return Read(OldHashKey) is { Length: > 0 } hash && PinHasher.Verify(pin, Read(OldSaltKey) ?? string.Empty, hash);
        var parts = entry.Split(':');       // base64 has no colon
        return parts.Length == 2 && PinHasher.Verify(pin, parts[0], parts[1]);
    }

    public void Clear()
    {
        Remove(OldHashKey);
        Remove(OldSaltKey);
        Remove(Key);                        // last: stopped halfway, the PIN in force is still in force
    }
}
