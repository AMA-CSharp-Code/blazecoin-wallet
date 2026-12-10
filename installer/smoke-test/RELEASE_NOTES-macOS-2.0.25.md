# Blazecoin Wallet 2.0.25 (macOS)

Fixes from the bug-bounty reports of early December 2026, and the bundled node moves to
**Blazecoin Core 2.1.6**. Same wallet as the Windows 2.0.25, as a **universal** app for Apple Silicon and Intel Macs.
No coins could be taken through any of the reports.

**What changed since 2.0.24:**

- **Auto-payout keeps one destination for the whole payout.** A payout that goes out in several batches read the
  destination address again for each batch, so an address edited while a payout was under way was followed by the
  remaining batches without the usual address check. The destination is now read once per payout; that copy is
  checked, logged, paid in every batch and saved as the payee.
- **Housekeeping from a design review of the 2.0.24 fixes.** The checks added in 2.0.24 each live in one place now
  instead of in the pages. No change in behaviour is intended.

**Node 2.1.6 (bundled; the Mac moves from 2.1.5):**

- `sendall` with `send_max` completes on a wallet holding 27 or more post-quantum coins: it sends the most valuable
  coins that fit in one transaction.
- `signrawtransactionwithwallet` and `walletprocesspsbt` refuse to sign a payment to a SegWit address, which this
  chain cannot spend.
- `deriveaddresses` refuses SegWit descriptors.
- Script decoding uses the standard opcode rule again.
- Checkpoint at block 4,500,000.

Consensus is unchanged: 2.1.5 and 2.1.6 nodes follow the same block rules and stay on the same chain. No rescan or
re-index is needed; the new node starts on the same data.

The node is now also published on its own for macOS, in the Blazecoin Core 2.1.6 release.

**Credit:** reported through the bug bounty programme by **surya agung**; the node fixes by **Dira BM**. Thank you.

### Download & verify

- **`BlazecoinWalletV2-2.0.25-macOS-universal.zip`** — the wallet application (127 MB)

```
shasum -a 256 BlazecoinWalletV2-2.0.25-macOS-universal.zip
```

Expected:

```
f6286eeca48dade0186f0c4b04f66c29e45a7ac1e19fcd4dcdebc2dd44c80b2c
```

`SHA256SUMS` is signed with the Blazecoin release key; the signature is `SHA256SUMS.asc`. The public key and the
commands to check it are in `contrib/release-key/` of the `blazecoin-core` repository. Fingerprint:
`D917 DA4A D9EA 8B1A C026  CA44 6915 9512 7A77 ACDD`.

### Install or update

Quit the wallet first (that stops its node), unzip, and move **Blazecoin Wallet V2.app** into **/Applications**,
replacing the old one. Wallets, settings and chain data in `~/Library/Application Support/BlazecoinV2.0/` are kept,
and the 2.1.6 node picks them up as they are.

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


