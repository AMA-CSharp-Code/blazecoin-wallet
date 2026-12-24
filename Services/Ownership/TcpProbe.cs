using System.Net.Sockets;

namespace BlazecoinWallet.Maui.Services.Ownership;

/// <summary>"Does anything accept a connection there?" Behind an interface so that a test of an
/// address on another computer makes no connection that leaves this one (review of 2026-12-23).</summary>
public interface ITcpProbe
{
    Task<bool> AcceptsAsync(string host, int port);
}

/// <summary>Opens a connection and closes it. Not one byte is written to it.</summary>
public sealed class TcpProbe : ITcpProbe
{
    public async Task<bool> AcceptsAsync(string host, int port)
    {
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(host, port).WaitAsync(TimeSpan.FromSeconds(2));
            return client.Connected;
        }
        catch { return false; }
    }
}
