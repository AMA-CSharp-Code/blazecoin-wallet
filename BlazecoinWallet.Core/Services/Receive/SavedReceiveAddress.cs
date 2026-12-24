using System.Text.Json.Serialization;

namespace BlazecoinWallet.Core.Services.Receive;

/// <summary>
/// One row of the saved receive-address list, with the wallet it belongs to. The list used to be
/// rows of label and address only, shared by every wallet on the node (bug-bounty report
/// 2026-12-23): after a change of wallet the Receive page went on offering the previous wallet's
/// addresses, with a working QR code and Copy button.
/// <para>The JSON names are the ones released versions wrote (<c>Label</c>, <c>Address</c>), plus
/// <c>Wallet</c>. A row with no <c>Wallet</c> is a row no wallet has been shown to own: every row
/// of a list saved by an earlier version reads back that way, with nothing to convert.</para>
/// </summary>
public sealed class SavedReceiveAddress
{
    public string Label { get; set; } = "";
    public string Address { get; set; } = "";

    /// <summary>The name of the wallet that confirmed this address as its own, or null when none
    /// has. Left out of the JSON when null, so an unowned row is stored exactly as before.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Wallet { get; set; }
}
