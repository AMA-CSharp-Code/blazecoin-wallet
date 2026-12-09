using System.Text.Json;
using System.Text.Json.Nodes;

namespace Blazecoin.AtomicSwap;

/// <summary>
/// The three messages as text for passing by hand or by any channel. They carry no secret and
/// need no protection: each is checked against the chain. Two forms, both read by
/// <see cref="Decode"/>: one line of JSON with a "type" field, and a token (the same JSON as one
/// word with no quotes or spaces, so it survives a command line and a chat window).
/// </summary>
public static class SwapMessages
{
    public const string TokenPrefix = "blzswap1:";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string Encode(object message)
    {
        var type = message switch
        {
            SwapProposal => "proposal",
            SwapAcceptance => "acceptance",
            ContractNotice => "contract",
            _ => throw new ArgumentException("Not a swap message.", nameof(message)),
        };
        var node = JsonSerializer.SerializeToNode(message, message.GetType(), Json)!.AsObject();
        var tagged = new JsonObject { ["type"] = type };
        foreach (var (key, value) in node) tagged[key] = value?.DeepClone();
        return tagged.ToJsonString();
    }

    /// <summary>The message as one word.</summary>
    public static string EncodeToken(object message) =>
        TokenPrefix + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(Encode(message))).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>A <see cref="SwapProposal"/>, <see cref="SwapAcceptance"/> or <see cref="ContractNotice"/>, from either form.</summary>
    public static object Decode(string text)
    {
        text = text.Trim();
        if (text.StartsWith(TokenPrefix, StringComparison.Ordinal)) text = FromToken(text[TokenPrefix.Length..]);

        JsonNode? node;
        try { node = JsonNode.Parse(text); }
        catch (JsonException) { throw new FormatException("Not a swap message."); }
        try
        {
            object? message = (string?)(node as JsonObject)?["type"] switch
            {
                "proposal" => node.Deserialize<SwapProposal>(Json),
                "acceptance" => node.Deserialize<SwapAcceptance>(Json),
                "contract" => node.Deserialize<ContractNotice>(Json),
                _ => null,
            };
            if (message is null) throw new FormatException("Not a swap message: no known \"type\".");
            // A field left out arrives as null: refuse it here, not as a crash three calls later.
            var complete = message switch
            {
                SwapProposal p => Filled(p.SwapId, p.GiveChain, p.GetChain, p.SecretHashHex, p.InitiatorClaimKeyHashHex) && p.GiveSat > 0 && p.GetSat > 0,
                SwapAcceptance a => Filled(a.SwapId, a.ParticipantClaimKeyHashHex),
                ContractNotice c => Filled(c.SwapId, c.ContractHex, c.FundingTxId),
                _ => false,
            };
            return complete ? message : throw new FormatException("Not a swap message: a field is missing or of the wrong kind.");
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            throw new FormatException("Not a swap message: a field is missing or of the wrong kind.");
        }
    }

    private static bool Filled(params string?[] fields) => fields.All(f => !string.IsNullOrWhiteSpace(f));

    private static string FromToken(string body)
    {
        try
        {
            var base64 = body.Replace('-', '+').Replace('_', '/');
            return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '=')));
        }
        catch (FormatException)
        {
            throw new FormatException("Not a swap message: the token is damaged (copy all of it).");
        }
    }
}
