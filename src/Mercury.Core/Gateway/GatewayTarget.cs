namespace Mercury.Core.Gateway;

/// <summary>Where Mercury's backend is.</summary>
public abstract record GatewayTarget
{
    /// <summary>This machine's gateway owner, started by <c>hermes gateway ensure</c> if none runs.</summary>
    public sealed record Local(string? Profile = null) : GatewayTarget;

    /// <summary>A Hermes gateway elsewhere, gated by its dashboard session token (token mode). <paramref name="Headers"/>
    /// are extra headers sent with every request and the socket's upgrade, for access proxies in front of it.</summary>
    public sealed record Remote(Uri BaseUrl, string SessionToken, IReadOnlyDictionary<string, string>? Headers = null) : GatewayTarget
    {
        // The token never shows in logs or exception text.
        public override string ToString() => $"Remote {{ BaseUrl = {BaseUrl} }}";
    }
}
