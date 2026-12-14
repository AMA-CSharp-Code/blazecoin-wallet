using Blazecoin.AtomicSwap;
using Blazecoin.AtomicSwap.Cli;

// blzatomicswap: the swap proof's command line (ATOMIC_SWAPS.md s6 in the node repo).
// This file only starts things: the config is read by CliConfigLoader, the parts are built by
// SwapComposition, the command is found by CommandLine, and every swap rule is in the library.

var output = new ConsoleOutput();
var arguments = args.ToList();
var configAt = arguments.IndexOf("--config");
if (configAt < 0 || configAt + 1 >= arguments.Count)
{
    output.Error("blzatomicswap --config <file> <command>   (the config is always needed; see swap.example.json)");
    return CommandLine.Misused;
}

try
{
    var config = CliConfigLoader.Load(arguments[configAt + 1]);
    arguments.RemoveRange(configAt, 2);

    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };

    var services = SwapComposition.Build(config, http);
    // The journal holds this tool's private keys. A folder the tool made is private; one that was
    // already there is left alone, so say it when others on this machine can read it.
    if (PrivateFolder.OtherReaders(config.Journal) is { Count: > 0 } readers)
        output.Error($"warning: the journal folder {config.Journal} can be read by {string.Join(", ", readers)}. It holds private keys: restrict it to your own account.");
    return await new CommandLine(SwapComposition.Commands(services, output), output).RunAsync(arguments, stop.Token);
}
catch (CliException e)
{
    output.Error(e.Message);
    return CommandLine.Failed;
}
