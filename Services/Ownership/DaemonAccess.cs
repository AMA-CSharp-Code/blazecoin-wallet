using BlazecoinWallet.Core.Services;   // BlazecoindRpcService.HttpClientName
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BlazecoinWallet.Maui.Services.Ownership;

/// <summary>Registers everything between the RPC service and the wire: the named HttpClient,
/// the credential, the gate and the parts that set it. One call from MauiProgram, so the gate
/// cannot be left out of the client by accident, and so tests build the client the app does.</summary>
public static class DaemonAccess
{
    public static IServiceCollection AddDaemonAccess(this IServiceCollection services)
    {
        services.AddSingleton(sp => DaemonEndpoint.FromConfig(sp.GetRequiredService<IConfiguration>()));
        services.AddSingleton<DaemonGate>();
        services.AddSingleton<IDaemonGate>(sp => sp.GetRequiredService<DaemonGate>());
        services.AddSingleton<IDaemonGateSwitch>(sp => sp.GetRequiredService<DaemonGate>());
        services.AddSingleton<IListeningPortInspector>(_ => ListeningPortInspectors.ForThisPlatform());
        services.AddSingleton<IProcessInspector, SystemProcessInspector>();
        services.AddSingleton<IDaemonOwnerRecordStore>(_ => new DaemonOwnerRecordStore(DaemonOwnerRecordStore.DefaultDirectory()));
        services.AddSingleton<IDaemonLaunchLock>(_ => new FileDaemonLaunchLock(DaemonOwnerRecordStore.DefaultDirectory()));
        services.AddSingleton<ITcpProbe, TcpProbe>();
        services.AddSingleton<IDaemonOwnership, DaemonOwnership>();
        services.AddSingleton<IDaemonRecovery, DaemonRecovery>();

        // Auth is applied PER-REQUEST by RpcAuthHandler from RpcCredentials — explicit
        // rpcuser/rpcpassword if configured, otherwise Core's auto-generated datadir .cookie —
        // and only after the gate has let the request through. No shared password is baked into
        // the client, and a daemon cookie rotation is picked up. Timeout is infinite per-client:
        // the RPC service caps each call with a per-request CancellationToken.
        services.AddSingleton<RpcCredentials>();
        services.AddTransient<RpcAuthHandler>();
        // Registered under the RPC service's OWN constant, never a second spelling of the name: a
        // client asked for under any other name is the factory's default, with no gate at all
        // (review of 2026-12-23).
        services.AddHttpClient(BlazecoindRpcService.HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(NewTransport)
            .AddHttpMessageHandler<RpcAuthHandler>();
        return services;
    }

    /// <summary>The transport under the gate. No redirects: a reply that says "go there instead"
    /// would have the request body (which can hold a wallet passphrase) sent on to an address
    /// the gate never judged. No proxy: a request to the wallet's own node is not to pass
    /// through a third program on the way.
    /// <para>The MANAGED transport, named outright. <c>HttpClientHandler</c> is a different handler
    /// on each platform: on a Mac it is the system's own (NSUrlSession), which refuses "no proxy"
    /// with an exception of its own kind, so the first component that asked for the RPC service
    /// failed and the wallet never got past "Loading…" (first Mac run, 2026-12-23; every test runs
    /// on plain .NET, where the handler is this one, and could not see it). Catching that would
    /// have left the rule unkept on the Mac. <c>SocketsHttpHandler</c> takes both settings on every
    /// platform the wallet runs on, and is what the Windows build was using underneath already.</para></summary>
    public static HttpMessageHandler NewTransport() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
    };
}
