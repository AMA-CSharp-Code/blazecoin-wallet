namespace BlazecoinWallet.Lite.UI;

/// <summary>
/// A message as it was signed: the three parts of the proof, fixed together at the moment of signing.
/// What the page shows and what it copies come from here and nowhere else, so an address or a message
/// can never be paired with a signature made for another (bug-bounty report 2026-12-23: the result
/// named the address CURRENTLY chosen above the old signature, and Copy put the message currently in
/// the box beside it).
/// </summary>
public sealed record SignedMessage(string Address, string Message, string Signature)
{
    /// <summary>The proof as it is copied: what a verifier needs, one part to a line.</summary>
    public string ProofText => $"Address: {Address}\nMessage: {Message}\nSignature: {Signature}";
}

/// <summary>
/// The "Sign a Message" form: the address to sign with, the message, and the result of the last Sign.
/// Its one rule is that a result never outlives the inputs it was made from: assigning either input
/// drops the signature and any refusal (bug-bounty report 2026-12-23). The rule sits in the setters,
/// not in the page's event handlers, so no binding can change an input and leave a result standing.
/// </summary>
public sealed class SignMessageForm
{
    private string _address = string.Empty;
    private string _message = string.Empty;

    /// <summary>The address to sign with.</summary>
    public string Address
    {
        get => _address;
        set { _address = value ?? string.Empty; Forget(); }
    }

    /// <summary>The message to sign.</summary>
    public string Message
    {
        get => _message;
        set { _message = value ?? string.Empty; Forget(); }
    }

    /// <summary>What the last Sign produced, while the inputs are still the ones it was made from.</summary>
    public SignedMessage? Signed { get; private set; }

    /// <summary>Why the last Sign produced nothing, on the same terms.</summary>
    public string? Error { get; private set; }

    /// <summary>Signs the message as it stands. <paramref name="signer"/> is given the message and the
    /// address to sign with, and answers with the address it signed for and the signature.</summary>
    public void Sign(Func<string, string, (string Address, string Signature)> signer)
    {
        Forget();
        var message = _message;
        if (string.IsNullOrWhiteSpace(message)) { Error = "Enter a message to sign."; return; }
        try
        {
            var (address, signature) = signer(message, _address);
            Signed = new SignedMessage(address, message, signature);
        }
        catch (Exception ex) { Error = ex.Message; }
    }

    private void Forget()
    {
        Signed = null;
        Error = null;
    }
}
