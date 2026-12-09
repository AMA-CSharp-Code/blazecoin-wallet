using Blazecoin.AtomicSwap.Cli;

namespace Blazecoin.AtomicSwap.Tests;

/// <summary>
/// The command line with no node and no console: the commands run over two in-memory chains
/// and write to a list. Covers each command, the dispatcher, the config checks, and a whole
/// swap done with nothing but commands and the words they print.
/// </summary>
public class CommandLineTests
{
    private sealed class Lines : IOutput
    {
        public List<string> Out { get; } = [];
        public List<string> Errors { get; } = [];
        public void Line(string text) => Out.Add(text);
        public void Error(string text) => Errors.Add(text);
        public string Last => Out[^1];
    }

    /// <summary>One person's tool: its own journal folder, the shared chains, and what it printed.</summary>
    private sealed class Tool
    {
        private readonly CommandLine _commandLine;

        public Tool(SwapWorld world, string folder)
        {
            var services = SwapComposition.Build(new FileSwapJournal(folder), world.Chains, SwapWorld.Policy);
            _commandLine = new CommandLine(SwapComposition.Commands(services, Said), Said);
            Journal = services.Journal;
        }

        public Lines Said { get; } = new();
        public ISwapJournal Journal { get; }

        public Task<int> Run(params string[] arguments) => _commandLine.RunAsync(arguments, CancellationToken.None);

        /// <summary>The message this tool last asked to have sent, if it has not been taken yet.</summary>
        public string? TakeMessageToSend()
        {
            var index = Said.Out.FindLastIndex(l => l.StartsWith(StepReportPrinter.SendPrefix, StringComparison.Ordinal));
            if (index < 0) return null;
            var message = Said.Out[index][StepReportPrinter.SendPrefix.Length..];
            Said.Out.RemoveAt(index);
            return message;
        }
    }

    private static (Tool Alice, Tool Bob) Tools(SwapWorld w) => (new Tool(w, w.Alice.Folder), new Tool(w, w.Bob.Folder));

    [Fact]
    public async Task Propose_prints_one_word_that_carries_the_amounts_as_typed()
    {
        using var w = new SwapWorld();
        var (alice, _) = Tools(w);

        Assert.Equal(CommandLine.Ok, await alice.Run("propose", "BLZ", "0.5", "LTC", "0.02"));

        var proposal = Assert.IsType<SwapProposal>(SwapMessages.Decode(alice.Said.Last));
        Assert.Equal((50_000_000L, 2_000_000L, "BLZ", "LTC"), (proposal.GiveSat, proposal.GetSat, proposal.GiveChain, proposal.GetChain));
        Assert.StartsWith(SwapMessages.TokenPrefix, alice.Said.Last);
        Assert.DoesNotContain(' ', alice.Said.Last);
        Assert.DoesNotContain('"', alice.Said.Last);
    }

    [Fact]
    public async Task A_whole_swap_is_done_with_commands_and_the_words_they_print()
    {
        using var w = new SwapWorld();
        var (alice, bob) = Tools(w);

        await alice.Run("propose", "BLZ", "0.5", "LTC", "0.02");
        var id = ((SwapProposal)SwapMessages.Decode(alice.Said.Last)).SwapId;
        Assert.Equal(CommandLine.Ok, await bob.Run("accept", alice.Said.Last));
        Assert.Equal(CommandLine.Ok, await alice.Run("deliver", bob.Said.Last));
        Assert.Equal("taken in", alice.Said.Last);

        for (var round = 0; round < 40 && (alice.Journal.Load(id)!.Record.IsOpen || bob.Journal.Load(id)!.Record.IsOpen); round++)
        {
            Assert.Equal(CommandLine.Ok, await alice.Run("advance", id));
            if (alice.TakeMessageToSend() is { } toBob) Assert.Equal(CommandLine.Ok, await bob.Run("deliver", toBob));
            Assert.Equal(CommandLine.Ok, await bob.Run("advance", id));
            if (bob.TakeMessageToSend() is { } toAlice) Assert.Equal(CommandLine.Ok, await alice.Run("deliver", toAlice));
            w.A.Mine();
            w.B.Mine();
        }

        Assert.Equal(SwapOutcome.Claimed, alice.Journal.Load(id)!.Record.Outcome);
        Assert.Equal(SwapOutcome.Claimed, bob.Journal.Load(id)!.Record.Outcome);
        Assert.Empty(alice.Said.Errors);
        Assert.Empty(bob.Said.Errors);

        await alice.Run("list");
        Assert.Contains("Initiator", alice.Said.Last);
        Assert.Contains("Claimed", alice.Said.Last);
        Assert.Contains("give 0.5 BLZ, get 0.02 LTC", alice.Said.Last);
    }

    [Fact]
    public async Task Show_prints_the_record_and_never_a_key_or_the_secret()
    {
        using var w = new SwapWorld();
        var (alice, _) = Tools(w);
        await alice.Run("propose", "BLZ", "0.5", "LTC", "0.02");
        var id = ((SwapProposal)SwapMessages.Decode(alice.Said.Last)).SwapId;
        var secrets = alice.Journal.Load(id)!.Secrets;

        Assert.Equal(CommandLine.Ok, await alice.Run("show", id));

        Assert.Contains("\"Step\": \"Negotiating\"", alice.Said.Last);
        Assert.DoesNotContain(secrets.SecretHex!, alice.Said.Last);
        Assert.DoesNotContain(secrets.ClaimKeyHex, alice.Said.Last);
        Assert.DoesNotContain(secrets.RefundKeyHex, alice.Said.Last);
        Assert.Equal(CommandLine.Failed, await alice.Run("show", "nosuchswap"));
    }

    [Fact]
    public async Task Run_steps_the_open_swaps_and_stops_when_told()
    {
        using var w = new SwapWorld();
        var (alice, bob) = Tools(w);
        await alice.Run("propose", "BLZ", "0.5", "LTC", "0.02");
        var id = ((SwapProposal)SwapMessages.Decode(alice.Said.Last)).SwapId;
        await bob.Run("accept", alice.Said.Last);
        await alice.Run("deliver", bob.Said.Last);
        var services = SwapComposition.Build(alice.Journal, w.Chains, SwapWorld.Policy);
        var said = new Lines();
        var run = new RunCommand(services.Journal, services.Engine, new StepReportPrinter(services.Negotiator, said), said);
        using var stop = new CancellationTokenSource();

        var running = run.RunAsync(["1"], stop.Token);
        for (var i = 0; i < 100 && alice.Journal.Load(id)!.Record.Step < SwapStep.Funded; i++) await Task.Delay(50);
        w.A.Mine();
        await Task.Delay(2500);   // two more ticks with nothing new to say
        stop.Cancel();
        await running;

        Assert.Equal(SwapStep.Funded, alice.Journal.Load(id)!.Record.Step);
        Assert.Single(said.Out, l => l.StartsWith(StepReportPrinter.SendPrefix, StringComparison.Ordinal));
        Assert.Equal(said.Out.Count, said.Out.Distinct().Count());   // nothing is said twice
    }

    [Fact]
    public async Task Resume_lets_a_parked_swap_go_on()
    {
        using var w = new SwapWorld { BobActs = false };
        var id = await w.AgreeAsync();
        await w.PumpAsync(id, 5);
        w.A.Mine(200);
        w.A.RefuseAll = true;
        await w.PumpAsync(id, 10);
        Assert.NotNull(w.Alice.Record(id).ParkedReason);
        var (alice, _) = Tools(w);

        await alice.Run("list");
        Assert.Contains("PARKED", alice.Said.Last);
        Assert.Equal(CommandLine.Ok, await alice.Run("resume", id));

        Assert.Null(w.Alice.Record(id).ParkedReason);
    }

    // ---- what a person gets wrong ----

    [Theory]
    [InlineData("")]
    [InlineData("swap")]
    public async Task An_unknown_command_prints_the_help_which_lists_every_command(string typed)
    {
        using var w = new SwapWorld();
        var (alice, _) = Tools(w);

        Assert.Equal(CommandLine.Misused, await alice.Run(typed.Split(' ', StringSplitOptions.RemoveEmptyEntries)));

        foreach (var name in new[] { "propose", "accept", "deliver", "advance", "run", "list", "show", "resume" })
            Assert.Contains($"  {name}", alice.Said.Errors[0]);
        Assert.Contains("Back it up", alice.Said.Errors[0]);
    }

    [Fact]
    public async Task The_wrong_number_of_arguments_prints_that_commands_usage()
    {
        using var w = new SwapWorld();
        var (alice, _) = Tools(w);

        Assert.Equal(CommandLine.Misused, await alice.Run("propose", "BLZ", "1"));

        Assert.Equal("usage: propose <give chain> <give amount> <get chain> <get amount>", alice.Said.Errors[0]);
        Assert.Empty(alice.Journal.ListIds());
    }

    [Theory]
    [InlineData("propose", "BLZ", "lots", "LTC", "1")]          // not an amount
    [InlineData("propose", "BLZ", "0.000000001", "LTC", "1")]   // nine decimal places
    [InlineData("propose", "BLZ", "-1", "LTC", "1")]
    [InlineData("propose", "DOGE", "1", "LTC", "1")]            // a chain that is not configured
    [InlineData("accept", "blzswap1:@@@")]                      // a damaged token
    [InlineData("accept", "hello")]
    [InlineData("deliver", "{\"type\":\"contract\"}")]          // a message with nothing in it
    [InlineData("advance", "nosuchswap")]
    [InlineData("resume", "nosuchswap")]
    [InlineData("run", "soon")]
    public async Task A_mistake_is_answered_in_one_line_and_changes_nothing(params string[] arguments)
    {
        using var w = new SwapWorld();
        var (alice, _) = Tools(w);

        Assert.Equal(CommandLine.Failed, await alice.Run(arguments));

        Assert.Single(alice.Said.Errors);
        Assert.DoesNotContain("   at ", alice.Said.Errors[0]);   // a sentence, not a stack trace
        Assert.Empty(alice.Journal.ListIds());
        Assert.Equal(0, w.A.FundingsPrepared);
    }

    [Fact]
    public async Task Accept_takes_only_a_proposal_and_deliver_only_the_other_two()
    {
        using var w = new SwapWorld();
        var (alice, bob) = Tools(w);
        await alice.Run("propose", "BLZ", "0.5", "LTC", "0.02");
        var proposal = alice.Said.Last;
        await bob.Run("accept", proposal);
        var acceptance = bob.Said.Last;

        Assert.Equal(CommandLine.Failed, await alice.Run("accept", acceptance));
        Assert.Equal(CommandLine.Failed, await alice.Run("deliver", proposal));
        Assert.Equal(CommandLine.Ok, await alice.Run("deliver", acceptance));
        Assert.Equal(CommandLine.Ok, await alice.Run("deliver", acceptance));       // the same again changes nothing
    }

    // ---- the config ----

    private static ChainConfig Chain(string name) => new(name, "http://127.0.0.1:1234", "cookie", null, null, "swap", 30, 20, 10_000, 240, null);
    private static CliConfig Config(params ChainConfig[] chains) => new("journal", chains, null);

    [Fact]
    public void A_complete_config_passes() => CliConfigLoader.Check(Config(Chain("BLZ"), Chain("LTC")));

    [Fact]
    public void The_example_config_in_the_repository_is_valid()
    {
        var folder = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(folder, "swap.example.json"))) folder = Path.GetDirectoryName(folder) ?? throw new FileNotFoundException("swap.example.json");

        var config = CliConfigLoader.Load(Path.Combine(folder, "swap.example.json"));

        Assert.Equal(["BLZ", "LTC"], config.Chains.Select(c => c.Name));
    }

    [Fact]
    public void Each_thing_wrong_with_a_config_is_named()
    {
        static string Wrong(CliConfig config) => Assert.Throws<CliException>(() => CliConfigLoader.Check(config)).Message;

        Assert.Contains("journal", Wrong(Config(Chain("BLZ"), Chain("LTC")) with { Journal = " " }));
        Assert.Contains("two", Wrong(Config(Chain("BLZ"))));
        Assert.Contains("Two chains are named BLZ", Wrong(Config(Chain("BLZ"), Chain("BLZ"))));
        Assert.Contains("rpcUrl", Wrong(Config(Chain("BLZ"), Chain("LTC") with { RpcUrl = "localhost" })));
        Assert.Contains("wallet", Wrong(Config(Chain("BLZ"), Chain("LTC") with { Wallet = "" })));
        Assert.Contains("cookieFile", Wrong(Config(Chain("BLZ"), Chain("LTC") with { CookieFile = null, User = "u" })));
        Assert.Contains("positive", Wrong(Config(Chain("BLZ"), Chain("LTC") with { MinConfirmations = 0 })));
        Assert.Contains("policy", Wrong(Config(Chain("BLZ"), Chain("LTC")) with { Policy = new SwapPolicy(100, 100, 100) }));
        Assert.Contains("No config file", Assert.Throws<CliException>(() => CliConfigLoader.Load("no-such-file.json")).Message);
    }
}
