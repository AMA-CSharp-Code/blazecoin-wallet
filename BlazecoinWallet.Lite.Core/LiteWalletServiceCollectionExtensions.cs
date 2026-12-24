using BlazecoinWallet.Lite.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace BlazecoinWallet.Lite;

/// <summary>Composition settings for one lite-wallet head.</summary>
public sealed class LiteWalletOptions
{
    /// <summary>Ordered gateway failover list (Electrum model). Two independent Lite Mobile
    /// Indexer appliances — Strasbourg (SBG) then Beauharnois (BHS, different region) — each
    /// reachable by a vanity domain first (2026-08-17: the domain can outlive a VPS replacement,
    /// so a box swap becomes a DNS edit instead of a binary release) with its sslip.io name kept
    /// as the belt-and-braces fallback (works even if blazecoin.co.uk DNS itself breaks).
    /// blazecoin.co.uk was REMOVED: it points at domain parking today and at the production
    /// website gateway after cutover — neither serves the lite-gateway API. If the production
    /// site ever hosts one, add gw3.blazecoin.co.uk rather than the apex.</summary>
    public IReadOnlyList<string> GatewayUrls { get; init; } =
        ["https://gw.blazecoin.co.uk/", "https://gw2.blazecoin.co.uk/",
         "https://51-210-47-141.sslip.io/", "https://54-39-23-245.sslip.io/"];

    /// <summary>P2P fallback node endpoints; null → the chain's seed nodes.</summary>
    public IReadOnlyList<string>? P2PNodes { get; init; }

    /// <summary>True → read/relay via YOUR OWN daemon's RPC instead of the gateway.</summary>
    public bool UsePersonalNode { get; init; }

    /// <summary>Required when <see cref="UsePersonalNode"/> is true.</summary>
    public PersonalNodeOptions? PersonalNode { get; init; }

    /// <summary>Hook for the transport (e.g. the dev host's dev-cert bypass). Null → default handler.</summary>
    public Func<HttpMessageHandler>? InnerHandlerFactory { get; init; }

    /// <summary>Budget for an ordinary gateway call (an address, its coins, a proof, a relay):
    /// a healthy gateway answers in well under a second. Applied per gateway attempt by
    /// <see cref="RequestTimeoutHandler"/>, so a gateway that accepts the connection but never
    /// answers costs one budget before the next gateway is tried.</summary>
    public TimeSpan HttpTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Budget for the provenance trace — the one gateway call that legitimately takes
    /// long: the server walks a coin's whole mint ancestry. Under the single 30 s ceiling every
    /// mobile trace from 2026-10-26 was cut off by the client (gateway log: 499 at 30.5 s) and
    /// the page blamed the connection. Current gateways answer inside their own ~20 s time budget
    /// (plus up to 15 s queueing behind another trace); the margin covers a gateway that has not
    /// been updated yet.</summary>
    public TimeSpan TraceTimeout { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Disables the trustless header-chain sync for heads where per-header scrypt is
    /// prohibitive — measured 2026-08-03 on the WASM web head: ~56 ms/header interpreted,
    /// on a single thread, so one 250-header gateway batch freezes the tab ~14 s and a
    /// day's catch-up (~2,880 headers) is minutes. Confirmation counts are then taken
    /// from the gateway as-is — the same posture as personal-node mode, and the
    /// pre-header-sync wallet. FUNDS SAFETY IS UNAFFECTED: the C1/M3 value verifier
    /// (one scrypt per input) stays fully on. Revisit with WASM AOT or a JS scrypt
    /// bridge; the switch exists so a head can make that trade-off explicitly.
    /// </summary>
    public bool DisableHeaderChainSync { get; init; }
}

/// <summary>
/// THE composition root for a lite-wallet head (F3 — every head calls this instead of
/// wiring the graph by hand, so Droid/dev-host/iOS can never drift): data source
/// (gateway-with-failover or personal node), segregated read/relay registrations, the P2P
/// outage fallback, the null QR scanner (heads with a camera register theirs FIRST — TryAdd
/// lets the real one win), and the wallet service. The head must register its platform
/// <see cref="ISeedVault"/> itself — key custody is inherently per-platform.
/// </summary>
public static class LiteWalletServiceCollectionExtensions
{
    public static IServiceCollection AddLiteWallet(this IServiceCollection services, LiteWalletOptions options)
    {
        if (options.UsePersonalNode)
        {
            var node = options.PersonalNode
                ?? throw new InvalidOperationException("PersonalNode options are required when UsePersonalNode is set.");
            services.AddSingleton(sp => new PersonalNodeDataService(
                // scantxoutset is a chainstate scan — give it more rope than gateway calls.
                new HttpClient(options.InnerHandlerFactory?.Invoke() ?? new HttpClientHandler())
                { Timeout = TimeSpan.FromSeconds(60) },
                node,
                sp.GetRequiredService<ILoggerFactory>().CreateLogger<PersonalNodeDataService>()));
            services.AddSingleton<ILiteWalletData>(sp => sp.GetRequiredService<PersonalNodeDataService>());
            services.AddSingleton<IAddressLookup>(sp => sp.GetRequiredService<PersonalNodeDataService>());
            services.AddSingleton<IUtxoLookup>(sp => sp.GetRequiredService<PersonalNodeDataService>());
        }
        else
        {
            services.AddSingleton(_ =>
            {
                // Budgets sit INSIDE the failover (per attempt) so a gateway that accepts the
                // connection but never answers is treated like a dead one: the next gateway is
                // tried. HttpClient's own timeout is off — it is one ceiling for every call and a
                // provenance trace needs far more than an ordinary read (see RequestTimeoutHandler).
                var failover = new GatewayFailoverHandler(
                    options.GatewayUrls,
                    new RequestTimeoutHandler(options.HttpTimeout, options.TraceTimeout,
                        new ResponseSizeLimitHandler(options.InnerHandlerFactory?.Invoke() ?? new HttpClientHandler())));
                return new HttpClient(failover) { BaseAddress = failover.Primary, Timeout = Timeout.InfiniteTimeSpan };
            });
            services.AddSingleton(sp => new IndexerDataService(
                sp.GetRequiredService<HttpClient>(),
                sp.GetRequiredService<ILoggerFactory>().CreateLogger<IndexerDataService>()));
            services.AddSingleton<ILiteWalletData>(sp => sp.GetRequiredService<IndexerDataService>());
            // What the gateway client can do BESIDES read and relay, each registered under its own
            // name and handed to the consumer that needs it (audit 2026-11-09). They used to be
            // found by testing what the reader "is", so anything wrapped around the reader — a
            // cache, a log — silently switched a protection off. Personal-node mode registers none:
            // the user's own node is authoritative and there is nobody else to ask.
            services.AddSingleton<ISpendCrossCheck>(sp => sp.GetRequiredService<IndexerDataService>());
            services.AddSingleton<IAddressUsageCrossCheck>(sp => sp.GetRequiredService<IndexerDataService>());
            services.AddSingleton<IHeaderCrossCheck>(sp => sp.GetRequiredService<IndexerDataService>());
            services.AddSingleton<IAddressLookup>(sp => sp.GetRequiredService<IndexerDataService>());
            // The wallet's own coin read must tell a failed read from an empty one (2026-12-23).
            services.AddSingleton<IUtxoLookup>(sp => sp.GetRequiredService<IndexerDataService>());
            // The header feed: absent for a head that opted out (see DisableHeaderChainSync).
            if (!options.DisableHeaderChainSync)
                services.AddSingleton<IHeaderReader>(sp => sp.GetRequiredService<IndexerDataService>());
        }

        // ISP aliases — consumers depend on the slice they need, one instance serves both.
        services.AddSingleton<IChainReader>(sp => sp.GetRequiredService<ILiteWalletData>());
        services.AddSingleton<ITxRelay>(sp => sp.GetRequiredService<ILiteWalletData>());

        services.AddSingleton<IP2PBroadcaster>(new P2PBroadcaster());
        services.TryAddSingleton<IQrScanner, NullQrScanner>();
        // Gateway settings for the (advanced) Settings screen. Heads that persist across
        // launches register their own BEFORE this; TryAdd leaves theirs in place. The default
        // list here is the "reset" target and the current value at first run.
        services.TryAddSingleton<IGatewaySettings>(new InMemoryGatewaySettings(options.GatewayUrls));
        services.TryAddSingleton<IPersonalNodeSettings>(new InMemoryPersonalNodeSettings());
        services.TryAddSingleton<IP2PNodeSettings>(new InMemoryP2PNodeSettings(
            options.P2PNodes ?? P2PBroadcaster.DefaultSeedNodes));
        services.TryAddSingleton<IUnitSettings>(new InMemoryUnitSettings());
        services.TryAddSingleton<IExplorerSettings>(new InMemoryExplorerSettings());
        services.TryAddSingleton<ISkinSettings>(new InMemorySkinSettings());
        // Local convenience stores (labels / address book / watch-only) + app-lock. All
        // non-secret and TryAdd'd, so a head registers a persistent one BEFORE this to win.
        services.TryAddSingleton<ILabelStore, InMemoryLabelStore>();
        services.TryAddSingleton<IAddressBook, InMemoryAddressBook>();
        services.TryAddSingleton<IWatchList, InMemoryWatchList>();
        services.TryAddSingleton<IPinLock, InMemoryPinLock>();
        services.TryAddSingleton<IBiometricAuth, NullBiometricAuth>();
        services.AddSecretRevealGate();
        services.AddSingleton<IWatchBalances>(sp => new WatchBalances(
            sp.GetRequiredService<IChainReader>(), sp.GetRequiredService<IAddressLookup>()));
        // Screen-capture protection for pages that show a phrase or a key (2026-11-09). Default =
        // nothing to switch; a head whose platform can protect a window registers its own BEFORE this.
        services.TryAddSingleton<IScreenCaptureGuard, NullScreenCaptureGuard>();
        services.AddSingleton<AppLockSession>();
        // Locking (2026-08-23): the shared 🔒 button + idle policy call these. Default = the PIN
        // gate only; a head whose vault can be re-locked (web) registers its own BEFORE this.
        services.TryAddSingleton<IWalletLocker, PinGateWalletLocker>();
        services.TryAddSingleton<IAutoLockSettings, InMemoryAutoLockSettings>();
        // Address-rotation position. Heads that persist across launches register their own
        // BEFORE this; losing it is safe (restore gap-scans the chain).
        services.TryAddSingleton<IWalletStateStore, InMemoryWalletStateStore>();

        // Trustless header-chain sync (M3 residual): only the gateway feed serves headers
        // (registered above as IHeaderReader; the personal node has none and doesn't need one —
        // its own chainstate is authoritative). When present, it caps maturity to the
        // PoW-verified tip so a gateway can't fake confirmations. A head can opt out via
        // DisableHeaderChainSync (the WASM dev server does — see the option's doc); a null feed
        // makes Available false, which every consumer already handles as "fall back to the
        // gateway's counts". The second gateway its runs are put to is handed in beside it.
        services.AddSingleton(sp => new HeaderChainSync(
            sp.GetService<IHeaderReader>(),
            sp.GetRequiredService<IWalletStateStore>(),
            crossCheck: sp.GetService<IHeaderCrossCheck>()));

        // Trustless input verifier (C1/M3) ONLY for a semi-trusted source — gateway mode.
        // Personal-node values come from the user's own chainstate, so there's nobody to
        // distrust and the extra round trips are pointless.
        services.AddSingleton(sp => new LiteWalletService(
            sp.GetRequiredService<ISeedVault>(),
            sp.GetRequiredService<IChainReader>(),
            sp.GetRequiredService<ITxRelay>(),
            sp.GetRequiredService<IP2PBroadcaster>(),
            options.P2PNodes,
            sp.GetRequiredService<IChainReader>().SupportsChainVerification
                ? new LiteTxVerifier(sp.GetRequiredService<IChainReader>(),
                    headerChain: sp.GetRequiredService<HeaderChainSync>())
                : null,
            sp.GetRequiredService<IWalletStateStore>(),
            sp.GetRequiredService<HeaderChainSync>(),
            spendCrossCheck: sp.GetService<ISpendCrossCheck>(),
            addressUsage: sp.GetService<IAddressUsageCrossCheck>(),
            utxoLookup: sp.GetRequiredService<IUtxoLookup>())
        {
            // Once per session, look one gap past the saved address counts for coins a restore
            // was told did not exist (bug-bounty report 2026-11-06, third round).
            LookAheadOnFirstRead = true,
            // The chain is known to reach the checkpoint this build ships, whoever the wallet reads
            // from: above the post-quantum fork, so no source is asked whether it is active
            // (review of 2026-12-23).
            ShippedCheckpointHeight = HeaderChainSync.MainnetCheckpoint.Height,
        });

        // Foreground incoming-payment detection (the layout starts it once unlocked).
        services.AddSingleton(sp => new IncomingPaymentWatcher(sp.GetRequiredService<LiteWalletService>()));

        // PQ_SIGNATURES §7.1 "update required before block N": polls the gateway's status for
        // the fork announcement (30 s, the layout starts it). Personal-node mode has no gateway
        // and nobody to announce — a null client keeps the banner silent for ever.
        // The banner is judged at the wallet's OWN verified tip where the head syncs headers
        // (a gateway's claimed height cannot carry it past a fork height); the web head has no
        // header sync and falls back to the gateway's figure.
        services.AddSingleton<Fork.IForkStatusService>(sp =>
        {
            var headers = sp.GetRequiredService<HeaderChainSync>();
            return new Fork.GatewayForkStatusService(
                options.UsePersonalNode ? null : sp.GetRequiredService<HttpClient>(),
                verifiedTip: () => headers.Available ? headers.VerifiedTipHeight : null);
        });

        // Transient comet recolour on the Home balance card (green = received, orange = sent).
        services.TryAddSingleton<CometPulse>();

        return services;
    }

    /// <summary>The second look before a recovery phrase is shown (2026-11-09): the wallet
    /// password where the head registered an <see cref="IWalletPassword"/>, else the PIN. The
    /// gate hands out the phrase itself, under the one guessing limit the PIN gate shares
    /// (<see cref="AttemptLimiter"/>, audit 2026-11-09). Changing the PIN goes past the same
    /// second look (<see cref="PinChanger"/>, 2026-12-19).</summary>
    public static IServiceCollection AddSecretRevealGate(this IServiceCollection services)
    {
        services.TryAddSingleton<AttemptLimiter>();
        services.TryAddSingleton<ISecondLook>(sp =>
            new SecondLook(sp.GetRequiredService<IPinLock>(), sp.GetService<IWalletPassword>(),
                sp.GetRequiredService<AttemptLimiter>(), sp.GetService<IWalletLocker>()));
        services.TryAddSingleton<ISecretRevealGate>(sp =>
            new SecretRevealGate(sp.GetRequiredService<ISecondLook>(),
                () => sp.GetRequiredService<LiteWalletService>().RevealMnemonicAsync()));
        services.TryAddSingleton<IPinChanger, PinChanger>();
        return services;
    }
}
