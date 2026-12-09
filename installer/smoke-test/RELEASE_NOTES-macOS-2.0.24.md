# Blazecoin Wallet 2.0.24 (macOS)

Fixes from the bug-bounty reports of 2026-11-30 (round nineteen, all rated Low), and the bundled node moves to
**Blazecoin Core 2.1.5**. Same wallet as the Windows 2.0.24, as a **universal** app for Apple Silicon and Intel Macs.

**What changed since 2.0.23:**

- **Send Max re-reads the balance at Confirm.** If the balance changed after the review, nothing is sent and the
  amount and fee are shown again.
- **Transactions page.** The page reads up to 100,000 rows of history. It now knows when a wallet has more than
  that: a banner, the row count and the export title say the history is cut, and no running balance is shown for it.
- **Consolidate Coins.** A ceiling set above any possible coin now simply means no ceiling.
- **Sweep and Consolidate.** A fee rate above 1 BLZ per kB is refused, and a plan with a negative fee or an output
  larger than its inputs is refused.

**Node 2.1.5 (bundled; the Mac moves from 2.1.3):**

- `listunspent` and `listtransactions` no longer slow down as a wallet uses more post-quantum addresses, and adding
  a transaction to the wallet is faster for the same reason (2.1.5).
- The bug-bounty fixes of 18 and 19 November (2.1.4): the burn guard covers post-quantum outputs, `dumpwallet` no
  longer stops the node, and header sync checks the Phoenix-413 difficulty as headers arrive.

Consensus is unchanged: 2.1.3, 2.1.4 and 2.1.5 nodes follow the same block rules and stay on the same chain. No
rescan or re-index is needed; the new node starts on the same data.

**Credit:** reported through the bug bounty programme. Thank you.

### Download & verify

- **`BlazecoinWalletV2-2.0.24-macOS-universal.zip`** — the wallet application (127 MB)

```
shasum -a 256 BlazecoinWalletV2-2.0.24-macOS-universal.zip
```

Expected:

```
61236d75718e38a0e0f4bd806bf878193fee10db621ce048f8fcf0499df1908a
```

### Install or update

Quit the wallet first (that stops its node), unzip, and move **Blazecoin Wallet V2.app** into **/Applications**,
replacing the old one. Wallets, settings and chain data in `~/Library/Application Support/BlazecoinV2.0/` are kept,
and the 2.1.5 node picks them up as they are.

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
