using System.Net;
using Microsoft.Extensions.Configuration;

namespace BlazecoinWallet.Maui.Services.Ownership;

/// <summary>The one address the wallet sends node RPC to: <c>Blazecoind:RpcUrl</c> from the
/// embedded appsettings, or <c>--rpcurl</c>. Parsed in one place so the part that launches the
/// node, the part that decides whose node it is and the part that lets requests out all mean
/// the same host and port.</summary>
public sealed record DaemonEndpoint(string Host, int Port)
{
    public const string DefaultUrl = "http://127.0.0.1:55413";

    public static DaemonEndpoint FromConfig(IConfiguration config) => Parse(config["Blazecoind:RpcUrl"]);

    /// <summary>An unreadable or missing URL falls back to the default, as the launch code
    /// always did.</summary>
    public static DaemonEndpoint Parse(string? url)
    {
        if (!TryParse(url, out var endpoint)) TryParse(DefaultUrl, out endpoint);
        return endpoint!;
    }

    private static bool TryParse(string? url, out DaemonEndpoint? endpoint)
    {
        endpoint = null;
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Port <= 0) return false;
        endpoint = new DaemonEndpoint(u.DnsSafeHost, u.Port);
        return true;
    }

    /// <summary>How the address is written for the user and the log.</summary>
    public string Display => Host.Contains(':') ? $"[{Host}]:{Port}" : $"{Host}:{Port}";

    /// <summary>True for a loopback address or the name <c>localhost</c>. Only such an address
    /// can be answered by a node this wallet started.</summary>
    public bool IsOnThisComputer =>
        IPAddress.TryParse(Host, out var ip) ? IPAddress.IsLoopback(ip) : Host.Equals("localhost", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when a request for <paramref name="uri"/> goes to this host and port.</summary>
    public bool Covers(Uri? uri) =>
        uri is { IsAbsoluteUri: true } && uri.Port == Port && string.Equals(uri.DnsSafeHost, Host, StringComparison.OrdinalIgnoreCase);

    /// <summary>Every address a connection to <see cref="Host"/> may land on: the address
    /// itself, or for <c>localhost</c> whatever it resolves to here.</summary>
    public IReadOnlyList<IPAddress> Addresses()
    {
        if (IPAddress.TryParse(Host, out var ip)) return [ip];
        try
        {
            var resolved = Dns.GetHostAddresses(Host);
            if (resolved.Length > 0) return resolved;
        }
        catch { /* fall through */ }
        return IsOnThisComputer ? [IPAddress.Loopback, IPAddress.IPv6Loopback] : [];
    }
}
