namespace BlazecoinWallet.Lite.UI;

/// <summary>
/// The "Verify a Message" form: the three parts of a proof as typed, and the verdict of the last check.
/// Its one rule is that a verdict never outlives the inputs it was about: assigning any of the three
/// drops it (bug-bounty report 2026-12-23: "Valid" stayed on screen over an address, a message or a
/// signature edited since, so a second, forged proof could sit under the verdict of the first). The
/// rule sits in the setters, not in the page's event handlers.
/// </summary>
public sealed class VerifyMessageForm
{
    private string _address = string.Empty;
    private string _message = string.Empty;
    private string _signature = string.Empty;

    public string Address
    {
        get => _address;
        set { _address = value ?? string.Empty; Verdict = null; }
    }

    public string Message
    {
        get => _message;
        set { _message = value ?? string.Empty; Verdict = null; }
    }

    public string Signature
    {
        get => _signature;
        set { _signature = value ?? string.Empty; Verdict = null; }
    }

    /// <summary>True: the signature is this address's for this message. False: it is not. Null: not
    /// checked, or an input has changed since it was.</summary>
    public bool? Verdict { get; private set; }

    /// <summary>Checks the proof as it stands. One with no address or no signature is not a proof.</summary>
    public void Check() =>
        Verdict = !string.IsNullOrWhiteSpace(_address) && !string.IsNullOrWhiteSpace(_signature)
                  && BlazecoinMessage.Verify(_address, _message, _signature);
}
