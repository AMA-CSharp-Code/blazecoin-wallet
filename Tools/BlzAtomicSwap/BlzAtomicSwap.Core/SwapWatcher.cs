namespace Blazecoin.AtomicSwap;

/// <summary>
/// The deadline watcher: on every tick it steps every open swap in the journal. It keeps nothing
/// in memory between ticks, so after a restart it picks up every swap where the journal left it,
/// and a refund whose time came while the tool was off is made on the first tick.
/// </summary>
public sealed class SwapWatcher(ISwapJournal journal, ISwapEngine engine, Action<StepReport>? onReport = null, Action<string, Exception>? onError = null)
{
    public async Task TickAsync(CancellationToken ct = default)
    {
        foreach (var id in journal.ListIds())
        {
            try
            {
                if (journal.Load(id) is not { Record.IsOpen: true }) continue;
                var report = await engine.AdvanceAsync(id, ct);   // not inside ?.Invoke(...): with no listener that would skip the step itself
                onReport?.Invoke(report);
            }
            catch (SwapBusyException) { /* another process has it: its job */ }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // One swap's failure (a node down, a bad answer, an unreadable entry) must not stop the others' deadlines.
                onError?.Invoke(id, e);
            }
        }
    }

    public async Task RunAsync(TimeSpan interval, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await TickAsync(ct);
            try { await Task.Delay(interval, ct); } catch (OperationCanceledException) { return; }
        }
    }
}
