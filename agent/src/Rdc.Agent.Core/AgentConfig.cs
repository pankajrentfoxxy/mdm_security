namespace Rdc.Agent.Core;

/// <summary>
/// Agent configuration. The agent talks outbound to exactly one RDC agent hostname over HTTPS and
/// never opens a listening port. Protocol, crypto and command validation land here in Phases 1-2.
/// </summary>
public sealed record AgentConfig(Uri AgentEndpoint)
{
    /// <summary>Disclosed display name used for the Windows service and Programs and Features (no masquerading).</summary>
    public const string ServiceName = "RdcAgent";
    public const string DisplayName = "RentFoxxy Device Control Agent";

    public static AgentConfig Parse(string endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
            throw new ArgumentException("Agent endpoint must be an absolute URL.", nameof(endpoint));
        if (uri.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("Agent endpoint must use HTTPS (TLS 1.3 + mTLS).", nameof(endpoint));
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException("Agent endpoint must not carry credentials, query or fragment.", nameof(endpoint));
        return new AgentConfig(new Uri(uri.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/"));
    }
}
