using BlazecoinWallet.Maui.Services.Ownership;

namespace BlazecoinWallet.Maui.Components;

/// <summary>What a page that refreshes itself in the background shows after one such refresh
/// (second Mac run of 2026-12-23). The Dashboard's quiet refresh kept the last good figures
/// through every failure, which is right for a node that is busy for a moment and wrong for a
/// node that is gone: with the wallet's node dead it went on showing "Active" and a peer count,
/// with no way to start the node from there, and a panel it had put up earlier stayed up after
/// the node had answered again.</summary>
public static class QuietRefresh
{
    /// <param name="shown">The error on screen before the refresh, or null.</param>
    /// <param name="failure">What the refresh threw, or null when the node answered.</param>
    /// <returns>The error to show now, or null for the page's figures.</returns>
    public static string? ErrorAfter(string? shown, Exception? failure) => failure switch
    {
        // The node answered: whatever was on screen is over.
        null => null,
        // The app has stopped sending to the port. The figures are no longer any node's, and
        // only Retry changes that: say so, in the refusal's own words.
        DaemonNotOursException refused => refused.Message,
        // Anything else (busy, starting, a timeout, a moment in which the system could not say
        // who holds the port) may pass by itself: what is on screen stays.
        _ => shown,
    };
}
