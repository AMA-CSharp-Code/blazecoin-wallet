namespace Blazecoin.AtomicSwap.Rpc;

/// <summary>The error codes a Bitcoin-family node answers with that this tool acts on. One place, so no two classes can disagree.</summary>
public static class RpcErrorCodes
{
    /// <summary>The node has no method of that name.</summary>
    public const int MethodNotFound = -32601;
    /// <summary>A general error. Nodes on a Bitcoin Core 0.14 code base also give it for an argument of the wrong kind.</summary>
    public const int Misc = -1;
    /// <summary>An argument of the wrong kind.</summary>
    public const int WrongType = -3;
    /// <summary>An argument the method does not accept.</summary>
    public const int InvalidParameter = -8;
    /// <summary>The node's rules refused the transaction; the message carries the reason's identifier.</summary>
    public const int Rejected = -26;
    /// <summary>The transaction is already in the chain.</summary>
    public const int AlreadyInChain = -27;

    /// <summary>True for the codes a node gives when it does not take an argument in the form it was sent.</summary>
    public static bool IsArgumentRefusal(int code) => code is Misc or WrongType or InvalidParameter;
}
