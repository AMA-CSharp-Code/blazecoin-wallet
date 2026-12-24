using System.Net.Http.Headers;
using BlazecoinWallet.Maui.Services.Ownership;

namespace BlazecoinWallet.Maui.Services;

/// <summary>Applies the daemon RPC HTTP Basic auth per request, from
/// <see cref="RpcCredentials"/> (explicit creds or the datadir cookie). Per-request
/// (not baked once into the HttpClient) so a daemon restart that rotates the cookie
/// is picked up automatically.
/// <para>It is also the last step before the wire, and asks the gate first: a request made
/// while what answers on the RPC port is not established as the wallet's own node fails HERE
/// with <see cref="DaemonNotOursException"/>, and nothing is sent: no credential, and no
/// request body either (bug-bounty report 2026-12-23: the wallet passphrases followed the
/// cookie to a listener the wallet did not start). Every page's RPC goes through this handler,
/// so none of them has to remember to ask.</para></summary>
public sealed class RpcAuthHandler(RpcCredentials creds, IDaemonGate gate) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var pass = await gate.AdmitAsync(request.RequestUri);
        var auth = creds.GetBasicAuth(pass);
        if (auth is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", auth);
        return await base.SendAsync(request, cancellationToken);
    }
}
