using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Blazecoin.AtomicSwap.Cli;

/// <summary>Where a command's words go. Commands never touch the console themselves.</summary>
public interface IOutput
{
    void Line(string text);
    void Error(string text);
}

public sealed class ConsoleOutput : IOutput
{
    public void Line(string text) => Console.Out.WriteLine(text);
    public void Error(string text) => Console.Error.WriteLine(text);
}

/// <summary>One command of the tool.</summary>
public interface ICommand
{
    string Name { get; }
    /// <summary>The arguments after the name, as shown in the help ("&lt;swap id&gt;").</summary>
    string Arguments { get; }
    string Help { get; }
    /// <summary>True when this many arguments can be right.</summary>
    bool Accepts(int argumentCount);
    Task RunAsync(IReadOnlyList<string> arguments, CancellationToken ct);
}

/// <summary>Prints what a step did and, once our contract is funded, the message the other side needs.</summary>
public sealed class StepReportPrinter(ISwapNegotiator negotiator, IOutput output)
{
    public const string SendPrefix = "send to the other side: ";

    private readonly Dictionary<string, string> _last = [];

    public void Print(StepReport report)
    {
        var line = $"{report.SwapId}  {report.Step}{(report.Outcome == SwapOutcome.None ? "" : " " + report.Outcome)}: {report.What}";
        // A watcher looks at a waiting swap every few seconds: say a thing once, not every time.
        if (_last.GetValueOrDefault(report.SwapId) == line) return;
        _last[report.SwapId] = line;
        output.Line(line);
        if (report.Step == SwapStep.Funded && negotiator.OurContractNotice(report.SwapId) is { } notice)
            output.Line(SendPrefix + SwapMessages.EncodeToken(notice));
    }
}

public sealed class ProposeCommand(ISwapNegotiator negotiator, IOutput output) : ICommand
{
    public string Name => "propose";
    public string Arguments => "<give chain> <give amount> <get chain> <get amount>";
    public string Help => "start a swap; prints the proposal to send";
    public bool Accepts(int argumentCount) => argumentCount == 4;

    public async Task RunAsync(IReadOnlyList<string> arguments, CancellationToken ct) =>
        output.Line(SwapMessages.EncodeToken(await negotiator.ProposeAsync(arguments[0], Coins.Parse(arguments[1]), arguments[2], Coins.Parse(arguments[3]), ct)));
}

public sealed class AcceptCommand(ISwapNegotiator negotiator, IOutput output) : ICommand
{
    public string Name => "accept";
    public string Arguments => "<proposal>";
    public string Help => "join a swap; prints the acceptance to send back";
    public bool Accepts(int argumentCount) => argumentCount == 1;

    public async Task RunAsync(IReadOnlyList<string> arguments, CancellationToken ct)
    {
        if (SwapMessages.Decode(arguments[0]) is not SwapProposal proposal) throw new CliException("That message is not a proposal (use 'deliver' for the others).");
        output.Line(SwapMessages.EncodeToken(await negotiator.AcceptAsync(proposal, ct)));
    }
}

public sealed class DeliverCommand(ISwapNegotiator negotiator, IOutput output) : ICommand
{
    public string Name => "deliver";
    public string Arguments => "<acceptance or contract>";
    public string Help => "take in a message from the other side";
    public bool Accepts(int argumentCount) => argumentCount == 1;

    public Task RunAsync(IReadOnlyList<string> arguments, CancellationToken ct)
    {
        switch (SwapMessages.Decode(arguments[0]))
        {
            case SwapAcceptance acceptance: negotiator.Deliver(acceptance); break;
            case ContractNotice notice: negotiator.Deliver(notice); break;
            default: throw new CliException("A proposal is taken in with 'accept'.");
        }
        output.Line("taken in");
        return Task.CompletedTask;
    }
}

public sealed class AdvanceCommand(ISwapEngine engine, StepReportPrinter printer) : ICommand
{
    public string Name => "advance";
    public string Arguments => "<swap id>";
    public string Help => "do everything that can be done now";
    public bool Accepts(int argumentCount) => argumentCount == 1;

    public async Task RunAsync(IReadOnlyList<string> arguments, CancellationToken ct) => printer.Print(await engine.AdvanceAsync(arguments[0], ct));
}

public sealed class RunCommand(ISwapJournal journal, ISwapEngine engine, StepReportPrinter printer, IOutput output) : ICommand
{
    private const int DefaultSeconds = 15;

    public string Name => "run";
    public string Arguments => "[seconds]";
    public string Help => $"keep every open swap moving until stopped (looks every {DefaultSeconds} s by default)";
    public bool Accepts(int argumentCount) => argumentCount <= 1;

    public Task RunAsync(IReadOnlyList<string> arguments, CancellationToken ct)
    {
        var seconds = DefaultSeconds;
        if (arguments.Count == 1 && (!int.TryParse(arguments[0], NumberStyles.None, CultureInfo.InvariantCulture, out seconds) || seconds < 1))
            throw new CliException("The interval is a whole number of seconds.");
        var watcher = new SwapWatcher(journal, engine, printer.Print, (id, e) => output.Error($"{id}: {e.Message}"));
        return watcher.RunAsync(TimeSpan.FromSeconds(seconds), ct);
    }
}

public sealed class ListCommand(ISwapJournal journal, IOutput output) : ICommand
{
    public string Name => "list";
    public string Arguments => "";
    public string Help => "every swap in the journal";
    public bool Accepts(int argumentCount) => argumentCount == 0;

    public Task RunAsync(IReadOnlyList<string> arguments, CancellationToken ct)
    {
        foreach (var id in journal.ListIds())
        {
            SwapRecord r;
            try { r = journal.Load(id)!.Record; }
            catch (Exception e) when (e is JsonException or IOException) { output.Line($"{id}  UNREADABLE: {e.Message}"); continue; }
            output.Line($"{id}  {r.Role,-11} {r.Step,-15} {r.Outcome,-9} give {Coins.FromSatoshis(r.Ours.AmountSat)} {r.Ours.Chain}, get {Coins.FromSatoshis(r.Theirs.AmountSat)} {r.Theirs.Chain}"
                        + (r.ParkedReason is null ? "" : "  PARKED: " + r.ParkedReason));
        }
        return Task.CompletedTask;
    }
}

public sealed class ShowCommand(ISwapJournal journal, IOutput output) : ICommand
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public string Name => "show";
    public string Arguments => "<swap id>";
    public string Help => "one swap's record (never its keys or secret)";
    public bool Accepts(int argumentCount) => argumentCount == 1;

    public Task RunAsync(IReadOnlyList<string> arguments, CancellationToken ct)
    {
        var entry = journal.Load(arguments[0]) ?? throw new CliException($"No swap {arguments[0]} in the journal.");
        output.Line(JsonSerializer.Serialize(entry.Record, Json));   // the record only: the entry's secrets are never serialized here
        return Task.CompletedTask;
    }
}

public sealed class RaiseFeeCommand(ISwapEngine engine, StepReportPrinter printer) : ICommand
{
    public string Name => "raise-fee";
    public string Arguments => "<swap id> <fee in satoshis>";
    public string Help => "sign the waiting claim or refund again with a higher fee; 'advance' or 'run' then sends it";
    public bool Accepts(int argumentCount) => argumentCount == 2;
    public async Task RunAsync(IReadOnlyList<string> arguments, CancellationToken ct)
    {
        if (!long.TryParse(arguments[1], NumberStyles.None, CultureInfo.InvariantCulture, out var fee) || fee < 1)
            throw new CliException("The fee is a whole number of satoshis.");
        printer.Print(await engine.RaiseFeeAsync(arguments[0], fee, ct));
    }
}

public sealed class AbandonCommand(ISwapEngine engine, StepReportPrinter printer) : ICommand
{
    public string Name => "abandon";
    public string Arguments => "<swap id>";
    public string Help => "give up a swap that has sent nothing yet, and free the coins reserved for it";
    public bool Accepts(int argumentCount) => argumentCount == 1;
    public async Task RunAsync(IReadOnlyList<string> arguments, CancellationToken ct) => printer.Print(await engine.AbandonAsync(arguments[0], ct));
}

public sealed class ResumeCommand(ISwapEngine engine, IOutput output) : ICommand
{
    public string Name => "resume";
    public string Arguments => "<swap id>";
    public string Help => "let the tool act again on a swap it parked";
    public bool Accepts(int argumentCount) => argumentCount == 1;

    public Task RunAsync(IReadOnlyList<string> arguments, CancellationToken ct)
    {
        engine.Resume(arguments[0]);
        output.Line("resumed");
        return Task.CompletedTask;
    }
}
