namespace BlazecoinWallet.Maui;

/// <summary>Stands in for MAUI's OS clipboard (Microsoft.Maui.ApplicationModel.DataTransfer.Clipboard),
/// the one platform call the linked components make. It records what a page copied.</summary>
public static class Clipboard
{
    [ThreadStatic] private static List<string>? _copied;
    public static List<string> Copied => _copied ??= new List<string>();
    public static Task SetTextAsync(string? text) { Copied.Add(text ?? ""); return Task.CompletedTask; }
}
