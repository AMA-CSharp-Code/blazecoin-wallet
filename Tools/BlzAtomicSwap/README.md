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

**Status (2026-12-09): a proof, not a product.** Proven on regtest nodes: between two Blazecoin
chains, and between Blazecoin and Litecoin (Litecoin Core 0.21.5.8) in both directions. Not yet
on any public network, and not part of the wallet.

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

## The rules it keeps

- **Write, act, read.** A transaction is signed and written to the journal before it is sent.
  Whether it was sent is then read from the chain, never assumed, so a step is not done twice
  after a crash or a lost answer.
- **No answer is not an answer.** A broadcast that times out is neither a success nor a failure.
- **The other side is checked on the chain.** Their contract is parsed and rebuilt byte for byte,
  and its hash, key, amount, depth and time left are read from the chain before we fund or
  reveal the secret.
- **The secret is revealed only by the claim**, and only with enough blocks left for it to confirm.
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
  refund between Blazecoin and Litecoin, each way round. Skipped when the variables are not set.

What Litecoin needed (Litecoin Core 0.21 is a Bitcoin Core 0.21 code base):

- It has no `gettxspendingprevout`; the chain client then reads the mempool transaction by
  transaction. Nothing else in the tool changed.
- Its regtest stops at block 432 until a transaction pegs coins into MWEB, and
  CHECKLOCKTIMEVERIFY is a block rule only from block 1,351. The test set-up does both, so a
  refund is refused there by consensus and not only by the mempool's policy.

## Command line

```
blzatomicswap --config swap.json propose BLZ 100 LTC 0.05     (prints a proposal)
blzatomicswap --config swap.json accept  blzswap1:...          (the other side; prints an acceptance)
blzatomicswap --config swap.json deliver blzswap1:...          (take in an acceptance or a contract notice)
blzatomicswap --config swap.json run                           (keep every open swap moving)
blzatomicswap --config swap.json advance <swap id>             (or one push at a time)
blzatomicswap --config swap.json list | show <swap id> | resume <swap id>
```

A message is one word starting `blzswap1:`, with no quotes or spaces, so it can be pasted into
any shell or chat. It holds no secret. Taking in the same message twice changes nothing; a
different message for the same swap is refused. When the tool prints
`send to the other side: blzswap1:...`, that word is what the other side must `deliver`.

`swap.json` (see `swap.example.json`): a journal folder, and for each chain its node (`rpcUrl`,
`cookieFile` or `user`/`password`, `wallet`) and its numbers (`blockSpacingSeconds`,
`minConfirmations`, `spendFeeSatoshis`, `claimSafetyBlocks`).

Exit codes: 0 done, 1 could not do it (one line on the error stream says why), 2 not a command.

## Not done yet

- A public network: Litecoin testnet against a Blazecoin network that has the timelock rules.
- Lock times are block heights on both chains.
- Releasing the wallet's coin lock when a swap is abandoned before funding is sent (the node
  forgets the lock on restart).
