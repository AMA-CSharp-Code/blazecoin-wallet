using System.Net;

namespace BlazecoinWallet.Maui.Services.Ownership;

/// <summary>One listening TCP socket: the process that owns it and the address it is bound to.</summary>
public sealed record PortListener(int Pid, IPAddress Address);

/// <summary>Asks the operating system which processes listen on a TCP port. It sends nothing
/// and connects to nothing. Platform-specific, so behind this interface; a platform that
/// cannot tell answers null, and null is never read as "ours".
/// <para>How an inspector comes by its answer (a system call each time, or a helper program run
/// on another thread and its answer kept for a moment) is its own business: nothing above this
/// interface knows (review of 2026-12-23: a recheck interval used to be part of it).</para></summary>
public interface IListeningPortInspector
{
    /// <summary>False only where the platform offers no way to ask at all. An inspector that is
    /// there but could not tell this once is still true: it will be able to tell shortly, and
    /// until then the answer is "not known", not "anything goes".</summary>
    bool CanInspect { get; }

    /// <summary>Every listener on <paramref name="port"/>, on any address; empty when nobody
    /// listens; null when it is not known. Asked for every node request, so it never blocks the
    /// thread that asks: where finding out takes a moment, that happens elsewhere and is awaited.
    /// The answer is current: a system call's own, or at most a couple of seconds old.</summary>
    Task<IReadOnlyList<PortListener>?> ListenersOnAsync(int port);
}

public enum PortHolder
{
    /// <summary>The platform could not say who listens.</summary>
    Unknown,
    /// <summary>Nobody listens where a connection would land (yet).</summary>
    Nobody,
    /// <summary>Every listener a connection could land on belongs to the process asked about.</summary>
    Ours,
    /// <summary>A listener a connection could land on belongs to another process.</summary>
    SomeoneElse,
}

/// <summary>The rule for "does this process own the port the wallet connects to?", kept apart
/// from how the listeners are found so it can be tested on its own.</summary>
public static class PortOwnership
{
    /// <summary>A connection to <paramref name="target"/> can land on a listener bound to
    /// exactly that address or to a wildcard address. A listener on some other address of this
    /// computer cannot receive it and does not count either way.</summary>
    public static bool CanReceive(PortListener listener, IPAddress target) =>
        listener.Address.Equals(target) || listener.Address.Equals(IPAddress.Any) || listener.Address.Equals(IPAddress.IPv6Any);

    /// <summary>Who holds the port for connections to <paramref name="targets"/> (every address
    /// the wallet's node URL can resolve to). One listener of another process is enough for
    /// <see cref="PortHolder.SomeoneElse"/>; <see cref="PortHolder.Ours"/> needs a listener of
    /// <paramref name="pid"/> for every target and no other.</summary>
    public static PortHolder Of(IReadOnlyList<PortListener>? listeners, int pid, IReadOnlyList<IPAddress> targets)
    {
        if (listeners is null || targets.Count == 0) return PortHolder.Unknown;
        var uncovered = false;
        foreach (var target in targets)
        {
            var reachable = listeners.Where(l => CanReceive(l, target)).ToList();
            if (reachable.Any(l => l.Pid != pid)) return PortHolder.SomeoneElse;
            if (reachable.Count == 0) uncovered = true;
        }
        return uncovered ? PortHolder.Nobody : PortHolder.Ours;
    }

    /// <summary>True when any process at all listens where a connection to one of
    /// <paramref name="targets"/> would land.</summary>
    public static bool AnyoneListens(IReadOnlyList<PortListener>? listeners, IReadOnlyList<IPAddress> targets) =>
        listeners is not null && listeners.Any(l => targets.Any(t => CanReceive(l, t)));
}

/// <summary>Picks the inspector for the platform the app runs on.</summary>
public static class ListeningPortInspectors
{
    public static IListeningPortInspector ForThisPlatform()
    {
        if (OperatingSystem.IsWindows()) return new WindowsListeningPortInspector();
        var unix = OperatingSystem.IsMacOS() || OperatingSystem.IsMacCatalyst() || OperatingSystem.IsLinux();
        return unix && LsofListeningPortInspector.IsInstalled ? new LsofListeningPortInspector() : new NoListeningPortInspector();
    }
}

/// <summary>For a platform with no way to ask: it never knows.</summary>
public sealed class NoListeningPortInspector : IListeningPortInspector
{
    public bool CanInspect => false;
    public Task<IReadOnlyList<PortListener>?> ListenersOnAsync(int port) => Task.FromResult<IReadOnlyList<PortListener>?>(null);
}
