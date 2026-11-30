# Blazecoin Wallet 2.0.23 (macOS)

Fixes from the bug-bounty reports of 2026-11-18 and 2026-11-20. No coins could be taken through any of them. Same
wallet as the Windows 2.0.23, as a **universal** app for Apple Silicon and Intel Macs.

**What changed since 2.0.22:**

- **Unloading or removing the active wallet now shows the "Active Wallet Changed" notice.** The window moved to
  another loaded wallet without saying so, so a new passphrase or a fresh receiving address could go to the wallet it
  had moved to. The notice now appears first, and nothing that changes a wallet runs until you press OK on it. Sends
  were already tied to the wallet they were prepared for and were not affected.
- **Vintage send.** When the wallet could not be checked for post-quantum keys, the change quietly went to a legacy
  address. The send now stops with no change address and asks you to try again.
- **Quantum Exposure Scanner.** It stopped reading a wallet's history after 100,000 rows, so a very busy wallet was
  not scanned to the end. It now reads the whole history.

The bundled node is still **Blazecoin Core 2.1.3**, the same node as in 2.0.20 to 2.0.22.

**Credit:** reported through the bug bounty programme by **devagent007** and by two researchers whose names will be
added here once they have confirmed how they would like to be credited. Thank you.

### Download & verify

- **`BlazecoinWalletV2-2.0.23-macOS-universal.zip`** — the wallet application (127 MB)

```
shasum -a 256 BlazecoinWalletV2-2.0.23-macOS-universal.zip
```

Expected:

```
0fad4f3b63c902b12cbaf8ae211fd336f94282be5b25f70ed314cda454cdee3a
```

### Install or update

Quit the wallet first (that stops its node), unzip, and move **Blazecoin Wallet V2.app** into **/Applications**,
replacing the old one. Wallets, settings and chain data in `~/Library/Application Support/BlazecoinV2.0/` are kept.

The build is ad-hoc signed, not notarized, so Gatekeeper blocks the first launch of each new download:

**macOS 15 (Sequoia) and later** — double-click the app, click **Done** on the "Apple could not verify…" dialog, open
**System Settings → Privacy & Security**, click **Open Anyway** next to the app and confirm. (On macOS 12–14:
right-click the app → **Open** → **Open**.)

**Any version, one Terminal command:**

```
xattr -dr com.apple.quarantine "/Applications/Blazecoin Wallet V2.app"
```

If the wallet appears to do nothing on its very first launch after a macOS update, quit it and open it again.

### Known limitations

- Requires macOS 12 (Monterey) or newer; PDF export requires macOS 15 or newer.
- Not notarized: the Gatekeeper step above is needed on every fresh download.
- Provenance needs the node's transaction index, which builds in the background after the first launch (about
  15 minutes on an M1).
- The Backup page has no folder picker on macOS — type or paste the destination path.
- Transaction exports save straight to `~/Downloads`.
