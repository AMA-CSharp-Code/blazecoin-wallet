# macOS 2.0.25 — build and smoke-test record (2026-12-09)

STATUS: BUILT on the Mac and installed on both Macs; PUBLISHED from the dev box 2026-12-09 (19:49–19:50Z) using the two files built here. This record was committed afterwards at Andrew's request.

Build brief (pasted by Andrew): node repo `blazecoin-v2` must be 71df23b17e, wallet repo `main` must be 5b7a2bc, run `installer/Build-MacRelease.sh --version 2.0.25` with the full node build (no --skip-daemon), report the exact output lines, do not publish/commit/push.

- Tips verified before building: Core 71df23b17e (version 2.1.6, checkpoint at block 4,500,000), wallet 5b7a2bc (2.0.25 / build 26); LFS pulled, no pointer stubs. Script exit 0, 17:12–17:20.
- Wallet zip: BlazecoinWalletV2-2.0.25-macOS-universal.zip, 133,489,670 bytes
  sha256 f6286eeca48dade0186f0c4b04f66c29e45a7ac1e19fcd4dcdebc2dd44c80b2c (recomputed; SHA256SUMS agrees)
  App 2.0.25 / build 26; wallet, blazecoind, blazecoin-cli all x86_64 + arm64; node and cli report v2.1.6; codesign --verify --deep OK; entitlements applied.
- NEW script step 3b, first run on a Mac, succeeded: node/Blazecoin-Core-V2.1.6-macos-universal.tar.gz, 11,801,337 bytes
  sha256 8fbd974e0c1a78c550180f86a414ae13926eaf83ce670a510d1b5f67eb6ef78d
  Contents: blazecoin-2.1.6/{blazecoind, blazecoin-cli, blazecoin.conf, README.txt}; no AppleDouble (._) entries; binaries universal, ad-hoc signed, signatures verify, both run and report v2.1.6; node code (__TEXT,__text per arch) equals the app bundle's.
  Per the script: this archive is for blazecoin-core release v2.1.6-macos, which the dev box creates and signs; upload from the Mac only after that, with
  gh release upload v2.1.6-macos <archive> -R AMA-CSharp-Code/blazecoin-core
- Files sent to the PC (192.168.1.29) over the LAN from a temporary web server on this Mac serving only those two files; both fetched with HTTP 200; server stopped and its folder removed.
- Installed on both Macs at Andrew's request (19:22–19:24): zip sha256 checked on each first; installed node sha256 equals the zip's on both; nodes /Blazecoin:2.1.6/ (version 20106) started on the existing data with no rescan; no crash reports; Primary loaded; txindex synced; asset_probe 735/735 errors 0; Intel on the Radeon. Catching up at check time: M1 4,472,651 of 4,476,641, Intel 4,495,746 of 4,500,533.
- NOT exercised by me: any 2.0.25 wallet feature by hand.
- Published by the dev box, not from the Mac: `v2.0.25-macos` on blazecoin-wallet (19:50:28Z, marked Latest, target mirror commit 0a665d4, assets: the zip, SHA256SUMS, SHA256SUMS.asc) and `v2.1.6-macos` on blazecoin-core (19:49:10Z, assets: the node archive, SHA256SUMS, SHA256SUMS.asc). `v2.0.25-windows` 19:49:32Z, `v2.1.6-windows`/`-linux` 19:49Z.
- Verified after publication: both public downloads re-hash to the values above (wallet zip f6286eec…c80b2c, node archive 8fbd974e…6ef78d), and the node release's SHA256SUMS lists the same hash for the macOS archive.
- The published release text is kept as RELEASE_NOTES-macOS-2.0.25.md (written on the dev box). RELEASE_NOTES.md in the local release folder is only the script's generated draft.
