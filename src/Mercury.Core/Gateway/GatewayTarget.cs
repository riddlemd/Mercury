namespace Mercury.Core.Gateway;

/// <summary>Where Mercury's backend is.</summary>
public abstract record GatewayTarget
{
    /// <summary>This machine's gateway owner, started by <c>hermes gateway ensure</c> if none runs.</summary>
    public sealed record Local(string? Profile = null) : GatewayTarget;

    /// <summary>A <c>hermes serve</c> elsewhere, gated by its dashboard session token.</summary>
    public sealed record Remote(Uri BaseUrl, string SessionToken) : GatewayTarget;
}
