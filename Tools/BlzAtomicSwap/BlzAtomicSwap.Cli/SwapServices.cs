using Blazecoin.AtomicSwap.Rpc;

namespace Blazecoin.AtomicSwap.Cli;

/// <summary>The parts a command can ask for.</summary>
public sealed record SwapServices(ISwapJournal Journal, ISwapNegotiator Negotiator, ISwapEngine Engine);

/// <summary>
/// The composition root: the one place that knows which concrete part stands behind each
/// interface. It builds them from the config and does nothing else.
/// </summary>
public static class SwapComposition
{
    public static SwapServices Build(CliConfig config, HttpClient http)
    {
        var chains = config.Chains.ToDictionary(c => c.Name, c =>
        {
            var rpc = new JsonRpcConnection(http, new RpcSettings(c.RpcUrl, c.CookieFile, c.User, c.Password));
            // One dialect per node: what the chain client learns of it, the wallet does not ask again.
            var dialect = new NodeDialect(rpc);
            return new ChainAccess(
                new ChainProfile(c.Name, c.BlockSpacingSeconds, c.MinConfirmations, c.SpendFeeSatoshis, c.ClaimSafetyBlocks),
                new RpcChainClient(rpc, dialect),
                new RpcFundingWallet(rpc, c.Wallet, c.FundingFeeRate, dialect));
        });
        return Build(new FileSwapJournal(config.Journal), chains, config.Policy ?? new SwapPolicy());
    }

    /// <summary>The same wiring over chains that already exist (a test's, or another front end's).</summary>
    public static SwapServices Build(ISwapJournal journal, IReadOnlyDictionary<string, ChainAccess> chains, SwapPolicy policy)
    {
        var signer = new LocalKeySigner();
        return new SwapServices(journal, new SwapNegotiator(journal, chains, signer), new SwapEngine(journal, chains, signer, policy));
    }

    /// <summary>Every command, each given only what it uses. A new command is a new class and one line here.</summary>
    public static IReadOnlyList<ICommand> Commands(SwapServices services, IOutput output)
    {
        var printer = new StepReportPrinter(services.Negotiator, output);
        return
        [
            new ProposeCommand(services.Negotiator, output),
            new AcceptCommand(services.Negotiator, output),
            new DeliverCommand(services.Negotiator, output),
            new AdvanceCommand(services.Engine, printer),
            new RunCommand(services.Journal, services.Engine, printer, output),
            new ListCommand(services.Journal, output),
            new ShowCommand(services.Journal, output),
            new ResumeCommand(services.Engine, output),
            new RaiseFeeCommand(services.Engine, printer),
            new AbandonCommand(services.Engine, printer),
        ];
    }
}
