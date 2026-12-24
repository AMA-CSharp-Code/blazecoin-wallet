# macOS node 2.2.1 — node-only build record (2026-12-16)

STATUS: BUILT on the Mac; PUBLISHED from the dev box as `v2.2.1-macos` on blazecoin-core, 2026-12-16 19:55:43Z, with SHA256SUMS and SHA256SUMS.asc. GitHub's digest for the public file equals the sha256 below. No release, tag or upload was made from the Mac.

Build brief (pasted by Andrew from the PC): pull the latest `blazecoin-v2`, run `installer/Build-MacRelease.sh --node-only` as for 2.2.0, hand the archive over. No commit was pinned.

- Built from Core 70f34d89e6, the branch tip at the time: 2.2.1 in `configure.ac` and `src/config/bitcoin-config.h`, working tree clean. Its commit message calls it a point release with the fixes from the outside review of 2.2.0 (235722da4e) and no consensus change.
- `--node-only` ran unchanged: 19:43-19:49, exit 0, both architectures from depends up.
- Result: `Blazecoin-Core-V2.2.1-macos-universal.tar.gz`, 11,805,879 bytes
  sha256 98f45d3ca7175758b099a5cefae2509532ad1fad8efed72421ff7d2f2e178e90
  Contents: blazecoin-2.2.1/{blazecoind, blazecoin-cli, blazecoin.conf, README.txt}; no AppleDouble (._) entries; both binaries universal (x86_64 + arm64), ad-hoc signed, signatures verify.
- `--version` of `blazecoind` and `blazecoin-cli` prints v2.2.1 for arm64 on the build Mac and for x86_64 on the Intel Mac.
- Sent to the PC over the LAN from a temporary web server on this Mac serving only that one file; fetched with HTTP 200; server stopped and its folder removed.
- Installed on both Macs at Andrew's request, the same LOCAL repack as for 2.2.0: the published 2.0.25 wallet zip (sha256 f6286eec...c80b2c) with the two node programs replaced and the app signed again (`codesign --verify --deep --strict` OK, app-sandbox false). The wallet is still 2.0.25. Both nodes report `/Blazecoin:2.2.1/`, started on their existing data with no rescan or reindex, and reached the tip, block 4,520,454, with 5 and 7 peers, one wallet loaded on each, the same block hash at 4,520,450 and no node warnings; no error or invalid-block lines in either log since the start. The repacked app is not a release file and is not to be published. To go back: install the 2.0.25 zip again (node 2.1.6).
- NOT exercised: the wallet's pages by hand on either Mac after the node change; the Core unit and functional tests on macOS; any Fork 3a behaviour (it starts at block 4,750,000).
