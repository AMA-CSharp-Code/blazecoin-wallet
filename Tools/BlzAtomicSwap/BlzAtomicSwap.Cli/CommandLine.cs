namespace Blazecoin.AtomicSwap.Cli;

/// <summary>
/// Finds the command a person asked for and runs it. It knows no command by name: the list it
/// is given is the whole of what the tool can do, and the help is written from that list.
/// </summary>
public sealed class CommandLine(IReadOnlyList<ICommand> commands, IOutput output)
{
    public const int Ok = 0, Failed = 1, Misused = 2;

    public async Task<int> RunAsync(IReadOnlyList<string> arguments, CancellationToken ct)
    {
        if (arguments.Count == 0 || commands.FirstOrDefault(c => c.Name == arguments[0]) is not { } command)
        {
            output.Error(Usage(commands));
            return Misused;
        }
        var rest = arguments.Skip(1).ToList();
        if (!command.Accepts(rest.Count))
        {
            output.Error($"usage: {command.Name} {command.Arguments}".TrimEnd());
            return Misused;
        }

        try
        {
            await command.RunAsync(rest, ct);
            return Ok;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Ok;   // stopped by the person
        }
        catch (Exception e) when (e is CliException or FormatException or ArgumentException or InvalidOperationException
                                      or KeyNotFoundException or SwapBusyException or HttpRequestException or IOException)
        {
            // What a person can act on: a bad argument, a message that does not fit, a node that is not there.
            output.Error(e.Message);
            return Failed;
        }
    }

    public static string Usage(IReadOnlyList<ICommand> commands)
    {
        var width = commands.Max(c => $"{c.Name} {c.Arguments}".TrimEnd().Length);
        var lines = commands.Select(c => $"  {$"{c.Name} {c.Arguments}".TrimEnd().PadRight(width)}   {c.Help}");
        return "blzatomicswap --config <file> <command>\n\n" + string.Join("\n", lines) + "\n\n"
             + "The journal folder holds this tool's swap keys and secrets. Back it up: a swap's coins\n"
             + "cannot be recovered from the wallet seed without it.";
    }
}
