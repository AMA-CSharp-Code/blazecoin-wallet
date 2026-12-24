namespace BlazecoinWallet.Lite.Data;

/// <param name="Answered">False when the source was unreachable or its answer unreadable. That
/// says nothing about the address.</param>
/// <param name="Summary">Null with <paramref name="Answered"/> true: the address was never used.</param>
public readonly record struct AddressLookup(bool Answered, LiteAddressSummary? Summary);

/// <summary><see cref="IChainReader.GetAddressAsync"/> for a caller that must tell "never used" from
/// "could not be read", which that method answers alike (null).</summary>
public interface IAddressLookup
{
    Task<AddressLookup> LookUpAddressAsync(string address, CancellationToken ct = default);
}
