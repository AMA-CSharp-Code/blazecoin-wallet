using System.Text.Json;

namespace Blazecoin.AtomicSwap.Cli;

/// <summary>The command line could not do what was asked; the message is for the person at the keyboard.</summary>
public sealed class CliException(string message) : Exception(message);

/// <summary>One chain in <c>swap.json</c>: how to reach its node and wallet, and the chain's numbers.</summary>
public sealed record ChainConfig(
    string Name, string RpcUrl, string? CookieFile, string? User, string? Password, string Wallet,
    int BlockSpacingSeconds, int MinConfirmations, long SpendFeeSatoshis, int ClaimSafetyBlocks, decimal? FundingFeeRate,
    bool AllowPlainRemoteRpc = false);

/// <summary><c>swap.json</c>: the journal folder, the chains, and (optionally) the time rules.</summary>
public sealed record CliConfig(string Journal, IReadOnlyList<ChainConfig> Chains, SwapPolicy? Policy);

/// <summary>Reads <c>swap.json</c> and says plainly what is wrong with it. It builds nothing.</summary>
public static class CliConfigLoader
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    public static CliConfig Load(string path)
    {
        if (!File.Exists(path)) throw new CliException($"No config file at {path}.");
        CliConfig? config;
        try { config = JsonSerializer.Deserialize<CliConfig>(File.ReadAllText(path), Json); }
        catch (JsonException e) { throw new CliException($"{path} is not valid JSON: {e.Message}"); }
        return Check(config ?? throw new CliException($"{path} is empty."));
    }

    public static CliConfig Check(CliConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.Journal)) throw new CliException("The config needs \"journal\": the folder that holds the swap records.");
        if (config.Chains is not { Count: >= 2 }) throw new CliException("The config needs at least two entries under \"chains\".");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chain in config.Chains)
        {
            if (string.IsNullOrWhiteSpace(chain.Name)) throw new CliException("A chain has no \"name\".");
            if (!seen.Add(chain.Name)) throw new CliException($"Two chains are named {chain.Name}.");
            if (!Uri.TryCreate(chain.RpcUrl, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
                throw new CliException($"{chain.Name}: \"rpcUrl\" must be an http address.");
            // The node's password, and with it the wallet, travels with every call. Over plain http
            // that is only safe on this machine.
            if (url.Scheme == "http" && !url.IsLoopback && !chain.AllowPlainRemoteRpc)
                throw new CliException($"{chain.Name}: \"rpcUrl\" is plain http to another machine ({url.Host}), which would send the node's password unprotected. "
                                       + "Use an SSH tunnel to 127.0.0.1 or https; or set \"allowPlainRemoteRpc\": true if the network between is your own.");
            if (string.IsNullOrWhiteSpace(chain.Wallet)) throw new CliException($"{chain.Name}: \"wallet\" names the node wallet that pays into contracts.");
            if (chain.CookieFile is null && (chain.User is null || chain.Password is null))
                throw new CliException($"{chain.Name}: give \"cookieFile\", or \"user\" and \"password\".");
            if (chain.BlockSpacingSeconds <= 0 || chain.MinConfirmations < 1 || chain.SpendFeeSatoshis < 0 || chain.ClaimSafetyBlocks < 1)
                throw new CliException($"{chain.Name}: blockSpacingSeconds, minConfirmations and claimSafetyBlocks must be positive.");
        }

        try { (config.Policy ?? new SwapPolicy()).Validate(); }
        catch (ArgumentException e) { throw new CliException("\"policy\": " + e.Message); }
        return config;
    }
}
