# blzatomicswap: the swap proof

The proof that a Blazecoin atomic swap works end to end, and the reference any venue's
integration is checked against. The plan and the design rules are in the node repository:
`ATOMIC_SWAPS.md` §3 (the contract), §6 (the proof), §6a (ACID and SOLID), §7 (tests).

> **Not for real coins yet.** This is a proof that runs on private test networks (regtest). Blazecoin
> mainnet does not enforce timelocks as a block rule until the "Timelocks" fork at block 4,750,000
> (node 2.2.0, not yet released). Until then a swap contract on mainnet could be refunded early by a
> miner. The tool asks each node whether the rule is active and **refuses to start a swap** on a chain
> where it is not.

It swaps coins between two Bitcoin-family chains with a hash-time-locked contract in P2SH (the
Decred `atomicswap` script). Signatures are classical ECDSA, as on every other chain: a swap
contract is not post-quantum.

**Status (2026-12-09): a proof, not a product.** Proven on regtest nodes, in both directions each:

| Blazecoin against | Node tested | Full swap | Early refund refused, refund after the lock |
|---|---|---|---|
| Blazecoin (a second chain) | a 2.2.0 build | yes | yes |
| Litecoin | Litecoin Core 0.21.5.8 | yes | yes |
| Bitcoin | Bitcoin Core 31.1 | yes | yes |
| Dogecoin | Dogecoin Core 1.14.9 | yes | yes |
| Pepecoin | 1.1.0 | yes | yes |
| Bellscoin | 3.1.1-rc2 | yes | yes |
| Dingocoin | 1.18.2.0 | yes | yes |
| Dogmcoin | 1.14.7.1 | yes | yes |
| Mydogecoin | 1.14.9.2 | yes | yes |
| Dogecoin2 | 0.0.7 | yes | yes |
| Cyberyen | 0.21.7 | yes | yes |
| Flopcoin | 2.0.0.0 | yes | yes |
| Bit | 4.0.0.0 | yes | yes |
| TrumPOW | 1.2.2 | yes | yes |

The ten from Pepecoin down were run with no code written for them: the any-coin test starts the
coin's daemon and asks it what kind of node it is (see Tests). For those the refund column was
run on the coin's own chain.

Tried and not testable on regtest (2026-12-09), which says nothing either way about the real chain:
Luckycoin, Junkcoin, Boska and BBQCoin (their regtest keeps real difficulty, about two minutes a
block); Canada eCoin, Sexcoin and Worldcoin (the daemon fails an assertion when started on
regtest); NewYorkCoin (no answer on regtest); Bonk and Marscoin (regtest cannot mine its first
block); Meowcoin (regtest stops accepting blocks at 180); Soqucoin (a duplicated field in its
node's answer, and it has no P2SH addresses). Earthcoin, Craftcoin and Shibacoin publish only a
graphical wallet.

Not yet on any public network, and not part of the wallet.

## The parts (one job each)

| Part | File | Its one job |
|---|---|---|
| Contract builder | `HtlcContract.cs` | Builds and parses the script, the claim and the refund. Pure: no network, disk or keys |
| Contract audit | `ContractAudit.cs` | The checks on the other side's contract before we fund or reveal. Pure |
| State machine | `SwapStateMachine.cs` | Given a swap's record and what the chains show, names the next step. Pure |
| Journal | `FileSwapJournal.cs` | The only part that writes to disk: one flushed JSON file per swap, one owner at a time |
| Signer | `LocalKeySigner.cs` | Makes a swap's keys and signs with them; nothing else touches a private key |
| Transactions | `SwapTransactions.cs` | Puts a signed claim or refund together from the record, the builder and the signer |
| Negotiator | `SwapNegotiator.cs` | Starts a swap and takes in the other side's messages. Moves no coins |
| Engine | `SwapEngine.cs` | Carries out decisions in order: read the chain, decide, write the intent, act |
| Deadline watcher | `SwapWatcher.cs` | Steps every open swap; works after a restart because it reads the journal |
| Transport | `Rpc/JsonRpcConnection.cs` | One JSON-RPC call to a node |
| Chain client | `Rpc/RpcChainClient.cs` | Reads and broadcasts on one coin's node. Uses no wallet |
| Funding wallet | `Rpc/RpcFundingWallet.cs` | Signs the payment into a contract and hands out payout scripts. Never broadcasts |

The command line (`BlzAtomicSwap.Cli`) is split the same way:

| Part | File | Its one job |
|---|---|---|
| Start-up | `Program.cs` | Finds `--config` and hands over. Nothing else |
| Config loader | `CliConfig.cs` | Reads `swap.json` and says plainly what is wrong with it |
| Composition root | `SwapServices.cs` | The one place that knows which concrete part stands behind each interface |
| Commands | `Commands.cs` | One class per command, each given only what it uses. They print through an interface, never to the console |
| Dispatcher | `CommandLine.cs` | Finds the command and runs it; the help is written from the command list |

A new command is a new class and one line in the composition root.

A new coin is a `ChainProfile` (block time, confirmations, fee) and, if its node does not speak
the Bitcoin JSON-RPC, a new chain client. Nothing else changes.

What differs between versions of a Bitcoin-family node is in one class, `Rpc/NodeDialect.cs`: a
call is tried the current way, the older way is used when the node refuses, and the answer is
remembered for that node. The chain client and the funding wallet hold no such knowledge, so a
new quirk of a node is one edit. The node's error codes are named once, in `Rpc/RpcErrorCodes.cs`.

## The rules it keeps

- **Write, act, read.** A transaction is signed and written to the journal before it is sent.
  Whether it was sent is then read from the chain, never assumed, so a step is not done twice
  after a crash or a lost answer.
- **No answer is not an answer.** A broadcast that times out is neither a success nor a failure.
- **The other side is checked on the chain.** Their contract is parsed and rebuilt byte for byte,
  and its hash, key, amount, depth and time left are read from the chain before we fund or
  reveal the secret.
- **Locks are clock times, not block heights.** A contract's refund opens when its chain's clock
  (the median time past) is after the lock time written in the script. A swap spans two chains,
  and time is the one thing that is the same on both: the order in which the two refunds open is
  fixed when the contracts are made, and a chain that slows down, stops or races ahead does not
  move one lock against the other. The side that funds second checks the first side's lock
  against its own chain's clock and against the first side's, and funds only if the first
  refund opens later than its own by the policy's margin on both. A contract locked by block
  height is not the swap contract: it is refused from the other side, and one of our own from
  an older version is parked.
- **A chain whose clock is not the present is not trusted with coins.** If a chain's clock is more
  than four hours behind this machine's (`maxClockLagSeconds` in the policy), its node is still
  syncing, or cut off, or the chain has stopped. Nothing is funded and our secret is not shown
  until it is current. Taking a refund, and claiming with a secret that is already public, are
  never held back.
- **The secret is revealed only by the claim**, and only with enough time left for it to confirm
  (`claimSafetyBlocks` at the chain's block spacing).
  That is asked when the claim is signed and asked again when it is sent: a tool that was stopped
  in between and comes back too late does not send it, and takes its own refund. The journal
  records that the claim may have left before the first attempt to send it; from then on the
  secret may be public, and the claim is sent however late it is.
- **Our own claim or refund is known by what it pays, not only by its id.** A copy of it with
  the signature re-encoded has another id; it still completes the swap.
- **The secret is read from what the node decoded** of the transaction that claimed our
  contract, so a transaction in a form this tool cannot parse does not hide it.
- **One secret, one swap; one process per swap.**
- **No swap on a chain without the timelock rule.** Each node is asked whether CHECKLOCKTIMEVERIFY
  is a block rule there (`getdeploymentinfo`, or `getblockchaininfo` on older nodes) before a swap
  is proposed or accepted. If either chain says no, or cannot say, nothing is started.
- **A refund the node keeps refusing is parked and reported**, not retried forever.

## Back up the journal folder

A swap's coins sit in a script, not at a key the wallet seed derives. The journal holds the
script, the swap's keys and (for the side that starts) the secret. **Without the journal folder
a swap in progress cannot be claimed or refunded, seed or no seed.** With it, a refund needs no
wallet at all (tested).

The folder holds private keys in plain text. When the tool creates it, it is made for your
account alone (on Windows it takes no access from the folder above; elsewhere it is mode 700).
A folder that already exists is left as it is, and the tool warns at start-up if other accounts
on the machine can read it. A save is flushed to the disk and so is putting it in place, so an
entry is not lost to a power cut after the tool has acted on it.

## Tests

```
dotnet test Tools/BlzAtomicSwap/BlzAtomicSwap.Tests
```

- Contract: the script byte for byte, strict parsing, claim and refund run through a script interpreter.
- Audit and state machine: tables, no chain and no disk.
- Whole swaps on two in-memory chains: claim, both refunds, the tool stopped at every journal
  write and restarted, broadcasts with no answer, two copies on one swap, a reused secret, a
  parked refund.
- The command line with no node and no console: each command, the help, the mistakes a person
  makes, the config checks, and a whole swap done with commands and the words they print.
- The built `blzatomicswap` executable as separate processes for the two sides, on Blazecoin and
  Litecoin regtest nodes: a swap with the command line alone; and one side killed outright at
  each stage and restarted, with the swap still completing once.
- Real nodes, each in its own temporary data folder. With `BLZ_SWAP_REGTEST_DAEMON` naming a
  `blazecoind.exe` that has the timelock rules (a 2.2.0 build): a full swap between two Blazecoin regtest
  chains; an early refund the node refuses; a refund after the lock made from the journal alone.
  With `LTC_SWAP_REGTEST_DAEMON` also naming a `litecoind.exe`: the same swap and the same
  refund between Blazecoin and Litecoin, each way round. `BTC_SWAP_REGTEST_DAEMON` (a
  `bitcoind.exe`) and `DOGE_SWAP_REGTEST_DAEMON` (a `dogecoind.exe`) do the same for Bitcoin and
  Dogecoin. Skipped when the variables are not set. All four together take about six minutes.

What Litecoin needed (Litecoin Core 0.21 is a Bitcoin Core 0.21 code base):

- It has no `gettxspendingprevout`; the chain client then reads the mempool transaction by
  transaction. Nothing else in the tool changed.
- Its regtest stops at block 432 until a transaction pegs coins into MWEB, and
  CHECKLOCKTIMEVERIFY is a block rule only from block 1,351. The test set-up does both, so a
  refund is refused there by consensus and not only by the mempool's policy.

**Any other coin.** Set `SWAP_REGTEST_COIN_DAEMON` to its daemon and `SWAP_REGTEST_COIN_NAME` to
a name for it (with `BLZ_SWAP_REGTEST_DAEMON`), and run the `AnyCoinRegtestTests`. Nothing about
the coin is written in the tests. The daemon is started on regtest and asked: named wallets or one
unnamed wallet; `generatetoaddress` or `generate`; its relay fee, from which the funding fee, the
claim fee and the amount swapped are set; whether it is a Litecoin-style chain that needs an MWEB
peg-in; and it is mined until it reports CHECKLOCKTIMEVERIFY as a block rule. A coin passes when
a swap completes in both directions and, on its own chain, an early refund is refused and the
refund after the lock is made from the journal alone.

What Bitcoin needed: nothing. Bitcoin Core 31.1 answers every call the tool makes.

What Dogecoin needed (Dogecoin Core 1.14 is a Bitcoin Core 0.14 code base). Each is tried the
current way first, and the older way is used when the node says it does not know the call:

- One unnamed wallet: set `"wallet": "*"` in `swap.json`.
- `signrawtransaction` and `validateaddress` stand in for `signrawtransactionwithwallet` and
  `getaddressinfo`; `createrawtransaction` takes its outputs as one object.
- It reports the timelock rule in an older shape (a list with `reject`), which the tool reads.
- It cannot give a block with its transactions in full, so each is read by id: the node must run
  with `txindex=1`. A transaction it cannot give is an error, never skipped. The node is known by
  the error code it gives for the current call and by then giving the same block the older way,
  not by the words of its error message.
- Its regtest makes CHECKLOCKTIMEVERIFY a block rule at block 1,351, like Litecoin's.
- Fees: its relay fee is 0.001 DOGE per 1,000 bytes. The tests pay 0.01 DOGE for a claim or a
  refund (`spendFeeSatoshis` 1000000) and 0.01 DOGE per 1,000 bytes to fund (`fundingFeeRate` 1000).

## Command line

```
blzatomicswap --config swap.json propose BLZ 100 LTC 0.05     (prints a proposal)
blzatomicswap --config swap.json accept  blzswap1:...          (the other side; prints an acceptance)
blzatomicswap --config swap.json deliver blzswap1:...          (take in an acceptance or a contract notice)
blzatomicswap --config swap.json run                           (keep every open swap moving)
blzatomicswap --config swap.json advance <swap id>             (or one push at a time)
blzatomicswap --config swap.json list | show <swap id> | resume <swap id>
blzatomicswap --config swap.json raise-fee <swap id> <satoshis>   (sign a waiting claim or refund again with a higher fee)
blzatomicswap --config swap.json abandon <swap id>                (give up a swap that has sent nothing; frees its coins)
```

`abandon` works only while the swap's funding transaction has never left this machine (the
journal records the first attempt to send it before it is made). After that the contract may be
on the chain, and the swap ends with a claim or with its refund.

`raise-fee` sends nothing itself: `advance` or `run` then sends the new transaction, in place of
the old one if that is still unconfirmed. Claims and refunds signal that they may be replaced
(BIP125). If the first one confirms after all, the swap completes just the same.

A message is one word starting `blzswap1:`, with no quotes or spaces, so it can be pasted into
any shell or chat. It holds no secret. Taking in the same message twice changes nothing; a
different message for the same swap is refused. When the tool prints
`send to the other side: blzswap1:...`, that word is what the other side must `deliver`.

`swap.json` (see `swap.example.json`): a journal folder, and for each chain its node (`rpcUrl`,
`cookieFile` or `user`/`password`, `wallet`, or `"*"` for a node with one unnamed wallet) and its numbers (`blockSpacingSeconds`,
`minConfirmations`, `spendFeeSatoshis`, `claimSafetyBlocks`).

The node's password travels with every call, so `rpcUrl` must be on this machine (`127.0.0.1`)
or `https`. Plain `http` to another machine is refused unless that chain sets
`"allowPlainRemoteRpc": true`; an SSH tunnel is the better answer.

Exit codes: 0 done, 1 could not do it (one line on the error stream says why), 2 not a command.

## Reading the secret from a claim

The side that funded second learns the secret from the other side's claim. It is read as **any 32-byte push in the
spending input whose SHA-256 is the contract's hash**, wherever it stands, and not by the shape this tool gives its
own claims. In P2SH a block accepts a claim with other pushes in front (a clean stack is a relay rule there, not a
block rule), and whoever claims first chooses the shape; with the reader this tool had until 2026-12-17 (exactly
five pushes, the secret third) such a claim, mined with a miner's help, left the other side parked while its own
contract ran towards the first side's refund. Shown on two Blazecoin regtest nodes: a six-push claim is taken by a
block, and the other side reads the secret and claims; with the old reader the same test ends parked.

## Not done yet

- A public network: Litecoin testnet against a Blazecoin network that has the timelock rules.
- **What clock-time locks do not cover.** A chain that makes no blocks at all cannot confirm a
  refund however open it is. If the chain of the side that funds second stops for longer than
  the policy's margin (12 hours by default) while the other chain runs, the first side's refund
  can still open first. And a claim needs blocks to confirm: after a long stop, the claim and
  the other side's refund can become valid together. Both are the nature of two chains, not of
  this tool; the margin and `claimSafetyBlocks` are the defence, and they are yours to set.
  Use amounts you can afford to lose while this is a proof.
- The clock of a chain is its median time past, which runs behind real time (about an hour on
  Bitcoin, a few minutes on Blazecoin). The margin must be longer than that lag.
- Two copies of the tool started within the same instant on a proposal are held apart by lock
  files; two machines sharing one journal folder over a network drive are not.
- If the tool stops in the instant between the wallet signing a funding transaction and the
  journal recording it, the coins stay reserved in the wallet until its node restarts. Every
  other case is covered: a signing that fails releases them at once, and `abandon` releases
  them for a swap that is given up before its funding is sent.
