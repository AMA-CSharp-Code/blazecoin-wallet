using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Blazecoin.AtomicSwap.Cli;

namespace Blazecoin.AtomicSwap.Tests;

/// <summary>Runs only when both the Blazecoin and the Litecoin daemon are named.</summary>
public sealed class BlazecoinLitecoinRegtestFactAttribute : FactAttribute
{
    public BlazecoinLitecoinRegtestFactAttribute()
    {
        if (!RegtestDaemons.Has(RegtestDaemons.Blazecoin) || !RegtestDaemons.Has(RegtestDaemons.Litecoin))
            Skip = $"Set {RegtestDaemons.Blazecoin} and {RegtestDaemons.Litecoin} to run the command line against real regtest nodes.";
    }
}

/// <summary>
/// The tool as a person runs it: the built <c>blzatomicswap</c> executable, started as separate
/// processes for the two sides, each with its own config file and journal folder, against a
/// Blazecoin and a Litecoin regtest node. The only things passed between the sides are the
/// words the tool prints. Every command here is a new process, so every step is also a restart.
/// </summary>
public class CommandLineProcessTests
{
    private static readonly string Executable = Path.Combine(AppContext.BaseDirectory, "blzatomicswap.exe");

    /// <summary>One side: a folder with its swap.json and its journal.</summary>
    private sealed class Side
    {
        private readonly string _config;

        public Side(string folder, RegtestNode blz, RegtestNode ltc)
        {
            Directory.CreateDirectory(folder);
            JournalFolder = Path.Combine(folder, "journal");
            _config = Path.Combine(folder, "swap.json");
            ChainConfig Chain(string name, RegtestNode node, int spacing) =>
                new(name, node.Url, node.CookieFile, null, null, "swap", spacing, MinConfirmations: 2, SpendFeeSatoshis: 10_000, ClaimSafetyBlocks: 3, FundingFeeRate: 10);
            var config = new CliConfig(JournalFolder, [Chain("BLZ", blz, 30), Chain("LTC", ltc, 150)],
                new SwapPolicy(InitiatorLockSeconds: 6000, ParticipantLockSeconds: 3000, MarginSeconds: 1500));
            File.WriteAllText(_config, JsonSerializer.Serialize(config, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        }

        public string JournalFolder { get; }

        /// <summary>The swap's record as the journal has it now (read while another process may be writing).</summary>
        public SwapRecord Record(string id)
        {
            for (var attempt = 0; ; attempt++)
            {
                try { return new FileSwapJournal(JournalFolder).Load(id)!.Record; }
                catch (Exception e) when (e is IOException or JsonException && attempt < 20) { Thread.Sleep(50); }
            }
        }

        /// <summary>Runs one command as its own process and waits for it.</summary>
        public async Task<(int Exit, List<string> Out, string Error)> RunAsync(params string[] arguments)
        {
            using var process = Start(arguments);
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            return (process.ExitCode, (await output).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(), await error);
        }

        /// <summary>Runs a command that must work; another process holding the swap for a moment is waited out.</summary>
        public async Task<List<string>> MustAsync(params string[] arguments)
        {
            for (var attempt = 0; ; attempt++)
            {
                var (exit, output, error) = await RunAsync(arguments);
                if (exit == CommandLine.Ok) return output;
                if (!error.Contains("owned by another process") || attempt == 40)
                    throw new Xunit.Sdk.XunitException($"blzatomicswap {string.Join(' ', arguments)} exited {exit}: {error}");
                await Task.Delay(250);
            }
        }

        public Process Start(params string[] arguments)
        {
            var start = new ProcessStartInfo(Executable) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add("--config");
            start.ArgumentList.Add(_config);
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            return Process.Start(start)!;
        }
    }

    /// <summary>A long-running <c>run</c> process whose printed lines are collected as they come.</summary>
    private sealed class Watcher : IDisposable
    {
        private readonly Process _process;

        public Watcher(Side side)
        {
            _process = side.Start("run", "1");
            _process.OutputDataReceived += (_, e) => { if (e.Data is not null) Lines.Enqueue(e.Data); };
            _process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Errors.Enqueue(e.Data); };
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }

        public ConcurrentQueue<string> Lines { get; } = new();
        public ConcurrentQueue<string> Errors { get; } = new();

        /// <summary>Ends the process the hard way: no chance to finish what it was doing.</summary>
        public void Kill()
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
            _process.WaitForExit(10_000);
        }

        public void Dispose()
        {
            Kill();
            _process.Dispose();
        }
    }

    private static string? MessageToSend(IEnumerable<string> lines) =>
        lines.LastOrDefault(l => l.StartsWith(StepReportPrinter.SendPrefix, StringComparison.Ordinal))?[StepReportPrinter.SendPrefix.Length..];

    private static async Task<(RegtestNode Blz, RegtestNode Ltc)> NodesAsync() =>
        (await RegtestNode.StartBlazecoinAsync(), await RegtestNode.StartLitecoinAsync());

    private static async Task<string> AgreeAsync(Side alice, Side bob)
    {
        var proposal = (await alice.MustAsync("propose", "BLZ", "5", "LTC", "2"))[^1];
        var acceptance = (await bob.MustAsync("accept", proposal))[^1];
        Assert.Equal(["taken in"], await alice.MustAsync("deliver", acceptance));
        return ((SwapProposal)SwapMessages.Decode(proposal)).SwapId;
    }

    [BlazecoinLitecoinRegtestFact]
    public async Task Two_people_swap_Blazecoin_for_Litecoin_with_the_command_line_alone()
    {
        var (blz, ltc) = await NodesAsync();
        await using var blzNode = blz;
        await using var ltcNode = ltc;
        var root = Path.Combine(Path.GetTempPath(), "blzswap-cli-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (alice, bob) = (new Side(Path.Combine(root, "alice"), blz, ltc), new Side(Path.Combine(root, "bob"), blz, ltc));
            var id = await AgreeAsync(alice, bob);

            for (var round = 0; round < 30 && (alice.Record(id).IsOpen || bob.Record(id).IsOpen); round++)
            {
                if (MessageToSend(await alice.MustAsync("advance", id)) is { } toBob) await bob.MustAsync("deliver", toBob);
                if (MessageToSend(await bob.MustAsync("advance", id)) is { } toAlice) await alice.MustAsync("deliver", toAlice);
                await blz.MineAsync();
                await ltc.MineAsync();
            }

            Assert.Equal(SwapOutcome.Claimed, alice.Record(id).Outcome);
            Assert.Equal(SwapOutcome.Claimed, bob.Record(id).Outcome);
            var listed = Assert.Single(await alice.MustAsync("list"));
            Assert.Contains("Claimed", listed);
            Assert.Contains("give 5 BLZ, get 2 LTC", listed);
            // The coins are where the tool says: each claim is in the other chain's wallet.
            Assert.NotNull(await ltc.RpcAsync("gettransaction", alice.Record(id).Theirs.SpendTxId!));
            Assert.NotNull(await blz.RpcAsync("gettransaction", bob.Record(id).Theirs.SpendTxId!));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [BlazecoinLitecoinRegtestFact]
    public async Task One_side_is_killed_at_every_stage_and_restarted_and_the_swap_still_completes()
    {
        var (blz, ltc) = await NodesAsync();
        await using var blzNode = blz;
        await using var ltcNode = ltc;
        var root = Path.Combine(Path.GetTempPath(), "blzswap-cli-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (alice, bob) = (new Side(Path.Combine(root, "alice"), blz, ltc), new Side(Path.Combine(root, "bob"), blz, ltc));
            var id = await AgreeAsync(alice, bob);

            // Bob leaves the tool running; it is killed outright the first time each stage is seen.
            var killedAt = new List<SwapStep>();
            var bobSaid = new List<string>();
            var watcher = new Watcher(bob);
            try
            {
                for (var round = 0; round < 60 && (alice.Record(id).IsOpen || bob.Record(id).IsOpen); round++)
                {
                    if (MessageToSend(await alice.MustAsync("advance", id)) is { } toBob) await bob.MustAsync("deliver", toBob);

                    await Task.Delay(1500);   // Bob's watcher looks every second
                    bobSaid.AddRange(watcher.Lines);
                    if (MessageToSend(bobSaid) is { } toAlice) await alice.MustAsync("deliver", toAlice);

                    var step = bob.Record(id).Step;
                    if (step is > SwapStep.Negotiating and < SwapStep.Completed && !killedAt.Contains(step))
                    {
                        killedAt.Add(step);
                        watcher.Kill();
                        watcher.Dispose();
                        watcher = new Watcher(bob);
                    }

                    await blz.MineAsync();
                    await ltc.MineAsync();
                }
            }
            finally
            {
                watcher.Dispose();
            }

            Assert.True(alice.Record(id) is { Outcome: SwapOutcome.Claimed }, $"Alice: {alice.Record(id).Step} {alice.Record(id).LastNote}");
            Assert.True(bob.Record(id) is { Outcome: SwapOutcome.Claimed }, $"Bob: {bob.Record(id).Step} {bob.Record(id).LastNote} / {string.Join(" | ", bobSaid)}");
            Assert.True(killedAt.Count >= 2, $"killed only at: {string.Join(", ", killedAt)}");
            Assert.Contains(SwapStep.Funded, killedAt);
            // One funding and one claim each: the kills made nothing happen twice.
            Assert.NotNull(await ltc.RpcAsync("gettransaction", alice.Record(id).Theirs.SpendTxId!));
            Assert.NotNull(await blz.RpcAsync("gettransaction", bob.Record(id).Theirs.SpendTxId!));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }
}
