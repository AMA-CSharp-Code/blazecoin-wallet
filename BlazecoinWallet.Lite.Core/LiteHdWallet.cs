using NBitcoin;

namespace BlazecoinWallet.Lite;

/// <summary>
/// The lite wallet's HD key manager: a BIP39 mnemonic is the ONLY backup artifact (a phone
/// can't ship a wallet.dat), from which every key derives deterministically along
/// m/44'/413'/account'/change/index (see <see cref="BlazecoinNetwork.Bip44CoinType"/>).
/// Addresses are legacy P2PKH ('B…') only — the chain has no segwit.
/// Network-parametrizable (mainnet default; the regtest harness passes
/// <see cref="BlazecoinNetwork.Regtest"/>) — key DERIVATION is network-independent, only
/// the address/WIF ENCODING changes.
/// This class holds key material in memory; PERSISTING the mnemonic/seed is the app head's
/// job (Android Keystore via SecureStorage), never this library's.
/// <para><b>Letting go of it</b> (bug-bounty report 2026-12-03): <see cref="Dispose"/> wipes what
/// can be wiped, the 32-byte post-quantum master seed and the root private key, drops the
/// phrase, and from then on every member that needs a secret throws
/// <see cref="ObjectDisposedException"/>, so a reference kept from before a lock gives nothing.
/// What CANNOT be wiped: the phrase is a .NET string (as is a WIF once made), which can only
/// be let go of for the collector, and a key already handed to a signer is that signer's.
/// Every member takes one lock, so a wipe never lands in the middle of a derivation: a key or
/// an address is made from the whole root or not at all.</para>
/// </summary>
public sealed class LiteHdWallet : IDisposable
{
    private readonly ExtKey _root;
    private readonly byte[] _pqMasterSeed;
    private readonly Network _network;
    private readonly object _gate = new();
    private string? _mnemonicWords;
    private bool _disposed;

    /// <summary>The mnemonic this wallet was created/restored from — show once for backup.</summary>
    public string MnemonicWords { get { lock (_gate) { ThrowIfDisposed(); return _mnemonicWords!; } } }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    /// <summary>Wipes the post-quantum master seed and the root private key and lets go of the phrase. Safe to call twice.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(_pqMasterSeed);
            _root.PrivateKey.Dispose();
            _mnemonicWords = null;
        }
    }

    private LiteHdWallet(Mnemonic mnemonic, string passphrase, Network? network)
    {
        _mnemonicWords = mnemonic.ToString();
        _root = mnemonic.DeriveExtKey(passphrase);
        // The post-quantum chain descends from the SAME BIP39 seed (PQ_SIGNATURES.md §6):
        // master_seed = HMAC-SHA512(key "Blazecoin PQ", data = 64-byte seed)[0:32]. The
        // mnemonic (+ passphrase) therefore already backs up every future BQ address.
        _pqMasterSeed = Pq.PqKeyDerivation.MasterSeedFromBip39Seed(mnemonic.DeriveSeed(passphrase));
        _network = network ?? BlazecoinNetwork.Instance;
    }

    /// <summary>Creates a brand-new wallet with a fresh 12- or 24-word English mnemonic.</summary>
    public static LiteHdWallet CreateNew(int words = 12, string passphrase = "", Network? network = null)
    {
        var wordCount = words switch
        {
            12 => WordCount.Twelve,
            24 => WordCount.TwentyFour,
            _ => throw new ArgumentOutOfRangeException(nameof(words), "Mnemonic must be 12 or 24 words."),
        };
        return new LiteHdWallet(new Mnemonic(Wordlist.English, wordCount), passphrase, network);
    }

    /// <summary>Restores a wallet from an existing mnemonic (validates the BIP39 checksum).</summary>
    public static LiteHdWallet Restore(string mnemonicWords, string passphrase = "", Network? network = null)
    {
        // NBitcoin's ctor validates the wordlist but NOT the checksum — a typo'd mnemonic
        // would silently restore to a different (empty) wallet. Fail loudly instead.
        var mnemonic = new Mnemonic(mnemonicWords, Wordlist.English);
        if (!mnemonic.IsValidChecksum)
            throw new FormatException("Invalid mnemonic: BIP39 checksum does not match (typo in the words?).");
        return new LiteHdWallet(mnemonic, passphrase, network);
    }

    /// <summary>Call with <see cref="_gate"/> held.</summary>
    private ExtKey DeriveKey(int index, int account, bool change)
    {
        ThrowIfDisposed();
        return _root.Derive(new KeyPath($"m/44'/{BlazecoinNetwork.Bip44CoinType}'/{account}'/{(change ? 1 : 0)}/{index}"));
    }

    /// <summary>An address needs only the slot's public key: its private key is wiped before this returns.</summary>
    private string AddressOf(int index, int account, bool change)
    {
        lock (_gate)
        {
            var slot = DeriveKey(index, account, change);
            using (slot.PrivateKey)
                return slot.GetPublicKey().GetAddress(ScriptPubKeyType.Legacy, _network).ToString();
        }
    }

    /// <summary>The P2PKH receive address at the given index (external chain).</summary>
    public string GetReceiveAddress(int index, int account = 0) => AddressOf(index, account, change: false);

    /// <summary>The P2PKH change address at the given index (internal chain).</summary>
    public string GetChangeAddress(int index, int account = 0) => AddressOf(index, account, change: true);

    /// <summary>The private key for a receive/change slot — used by the transaction signer. The key is the caller's from here: it outlives a <see cref="Dispose"/> of this wallet.</summary>
    public Key GetPrivateKey(int index, bool change = false, int account = 0)
    {
        lock (_gate) return DeriveKey(index, account, change).PrivateKey;
    }

    /// <summary>WIF export of a single key (prefix 154 on mainnet), for power users.</summary>
    public string GetWif(int index, bool change = false, int account = 0)
        => GetPrivateKey(index, change, account).GetWif(_network).ToString();

    /// <summary>The account-level extended PUBLIC key (m/44'/413'/account'), for watch-only:
    /// hand it to another device to monitor this wallet's receive balance with no keys.</summary>
    public string GetAccountXpub(int account = 0)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var accountKey = _root.Derive(new KeyPath($"m/44'/{BlazecoinNetwork.Bip44CoinType}'/{account}'"));
            using (accountKey.PrivateKey)
                return accountKey.Neuter().GetWif(_network).ToString();
        }
    }

    /// <summary>Signs a message with a receive-slot key (Blazecoin signed message — same
    /// magic as the daemon's signmessage). Verifies against the slot's P2PKH address.</summary>
    public string SignMessage(int index, string message, int account = 0)
        => BlazecoinMessage.Sign(GetPrivateKey(index, account: account), message);

    // ── Post-quantum chain (P2PQH, PQ_SIGNATURES.md §6) ─────────────────────────────────

    /// <summary>The 32-byte PQ master seed (secret) — the root of every ML-DSA-44 key.</summary>
    internal ReadOnlySpan<byte> PqMasterSeed { get { ThrowIfDisposed(); return _pqMasterSeed; } }

    /// <summary>The ML-DSA-44 key at PQ slot <paramref name="index"/>: ξ_i =
    /// TaggedHash("Blazecoin/MLDSA44/seed", master_seed ‖ uint32_le(i)), then FIPS 204
    /// KeyGen_internal. Deterministic, so a restore recovers every slot. Each call derives
    /// afresh (~1 ms); callers resolving many keys should keep the result.</summary>
    public Pq.PqKey GetPqKey(int index)
    {
        lock (_gate) { ThrowIfDisposed(); return Pq.PqKeyDerivation.Derive(_pqMasterSeed, index); }
    }

    /// <summary>The BQ (mainnet) / TQ (regtest) address at PQ slot <paramref name="index"/>.</summary>
    public string GetPqAddress(int index) => GetPqKey(index).Address(_network);

    /// <summary>
    /// A 32-byte key for authenticating state this wallet keeps OUTSIDE the vault (for example
    /// the remembered set of proven coins, <see cref="RememberedCoinsSeal"/>): HMAC-SHA512 keyed
    /// "Blazecoin lite state/&lt;purpose&gt;" over the root private key, first 32 bytes. It comes
    /// from the seed (and passphrase), so it survives a restore and nothing that can only write
    /// app storage can compute it. One purpose per use; it is never a spending key.
    /// </summary>
    public byte[] DeriveStateKey(string purpose)
    {
        byte[] secret;
        lock (_gate) { ThrowIfDisposed(); secret = _root.PrivateKey.ToBytes(); }
        try
        {
            return System.Security.Cryptography.HMACSHA512.HashData(
                System.Text.Encoding.UTF8.GetBytes("Blazecoin lite state/" + purpose), secret)[..32];
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(secret); }
    }
}
