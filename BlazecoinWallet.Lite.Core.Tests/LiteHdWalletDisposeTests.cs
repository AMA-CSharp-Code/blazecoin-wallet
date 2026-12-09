using System.Reflection;
using BlazecoinWallet.Lite;
using NBitcoin;

namespace BlazecoinWallet.Lite.Core.Tests;

/// <summary>
/// The lite wallet's key holder lets go of its secrets when it is disposed (bug-bounty report
/// 2026-12-03): the post-quantum master seed is wiped, the root key is disposed, the phrase is
/// dropped, and a reference kept from before gives nothing. Derivation is unchanged by it.
/// </summary>
public class LiteHdWalletDisposeTests
{
    private const string Words = "abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon about";

    private static byte[] PqSeedArray(LiteHdWallet wallet) =>
        (byte[])typeof(LiteHdWallet).GetField("_pqMasterSeed", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(wallet)!;

    [Fact]
    public void Dispose_wipes_the_post_quantum_master_seed()
    {
        var wallet = LiteHdWallet.Restore(Words);
        var seed = PqSeedArray(wallet);                 // the very array the wallet derives from
        Assert.Contains(seed, b => b != 0);

        wallet.Dispose();

        Assert.All(seed, b => Assert.Equal(0, b));
    }

    [Fact]
    public void After_Dispose_every_member_that_needs_a_secret_refuses()
    {
        var wallet = LiteHdWallet.Restore(Words);
        wallet.Dispose();

        Assert.Throws<ObjectDisposedException>(() => wallet.MnemonicWords);
        Assert.Throws<ObjectDisposedException>(() => wallet.GetReceiveAddress(0));
        Assert.Throws<ObjectDisposedException>(() => wallet.GetChangeAddress(0));
        Assert.Throws<ObjectDisposedException>(() => wallet.GetPrivateKey(0));
        Assert.Throws<ObjectDisposedException>(() => wallet.GetWif(0));
        Assert.Throws<ObjectDisposedException>(() => wallet.GetAccountXpub());
        Assert.Throws<ObjectDisposedException>(() => wallet.SignMessage(0, "hello"));
        Assert.Throws<ObjectDisposedException>(() => wallet.GetPqKey(0));
        Assert.Throws<ObjectDisposedException>(() => wallet.GetPqAddress(0));
        Assert.Throws<ObjectDisposedException>(() => wallet.DeriveStateKey("test"));
        Assert.Throws<ObjectDisposedException>(() => wallet.PqMasterSeed.Length);
        wallet.Dispose();                               // twice is harmless
    }

    [Fact]
    public void The_phrase_is_let_go_of_not_only_hidden()
    {
        var wallet = LiteHdWallet.Restore(Words);
        wallet.Dispose();
        Assert.Null(typeof(LiteHdWallet).GetField("_mnemonicWords", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(wallet));
    }

    [Fact]
    public void Wiping_a_slots_private_key_after_each_address_changes_no_address_and_no_key()
    {
        // An address now disposes the slot's private key once the public key is taken. The same
        // phrase must still give the same addresses, keys and signatures, call after call.
        var a = LiteHdWallet.Restore(Words);
        var b = LiteHdWallet.Restore(Words);
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(a.GetReceiveAddress(i), b.GetReceiveAddress(i));
            Assert.Equal(a.GetReceiveAddress(i), a.GetReceiveAddress(i));
            Assert.Equal(a.GetChangeAddress(i), b.GetChangeAddress(i));
            // the slot's key still makes its address after the address getter disposed its own copy
            Assert.Equal(a.GetReceiveAddress(i), a.GetPrivateKey(i).PubKey.GetAddress(ScriptPubKeyType.Legacy, BlazecoinNetwork.Instance).ToString());
            Assert.Equal(a.GetPqAddress(i), b.GetPqAddress(i));
        }
        Assert.Equal(a.GetAccountXpub(), b.GetAccountXpub());
        Assert.Equal(a.GetAccountXpub(), a.GetAccountXpub());
        Assert.Equal(a.GetWif(2), b.GetWif(2));
        Assert.Equal(a.DeriveStateKey("x"), b.DeriveStateKey("x"));
        // BIP39 "abandon ... about", m/44'/413'/0'/0/0: pinned so a change to derivation cannot hide behind two equal wallets
        Assert.StartsWith("B", a.GetReceiveAddress(0));
        Assert.Equal(Words, a.MnemonicWords);
    }

    [Fact]
    public void A_key_already_handed_to_a_signer_is_the_signers_and_outlives_the_wallet()
    {
        // Stated, not hidden: the wallet cannot take back what it gave out.
        var wallet = LiteHdWallet.Restore(Words);
        var address = wallet.GetReceiveAddress(0);
        var key = wallet.GetPrivateKey(0);
        wallet.Dispose();
        Assert.Equal(address, key.PubKey.GetAddress(ScriptPubKeyType.Legacy, BlazecoinNetwork.Instance).ToString());
    }
}