namespace TurboHTTP.Transport.Proxy
{
    /// <summary>
    /// How a request goes on the wire when a proxy is involved (#834): an argument of the HTTP/1.1
    /// serializer, so the caller's request is neither copied nor changed. The default value is a direct
    /// request: every field goes out as it is.
    /// </summary>
    internal readonly struct ProxyHop
    {
        private enum HopKind : byte
        {
            Direct,
            Forward,
            Tunnel
        }

        private readonly HopKind _kind;

        private ProxyHop(HopKind kind, string proxyAuthorization)
        {
            _kind = kind;
            ProxyAuthorization = proxyAuthorization;
        }

        /// <summary>
        /// Inside a CONNECT tunnel, to the origin: origin-form and no <c>Proxy-Authorization</c>
        /// (RFC 9110 section 11.7.2).
        /// </summary>
        internal static ProxyHop Tunnel => new ProxyHop(HopKind.Tunnel, null);

        /// <summary>
        /// To a forward proxy: absolute-form (RFC 9112 section 3.2.2), with
        /// <paramref name="proxyAuthorization"/> as the only <c>Proxy-Authorization</c>, or none when it is null.
        /// </summary>
        internal static ProxyHop Forward(string proxyAuthorization) =>
            new ProxyHop(HopKind.Forward, proxyAuthorization);

        /// <summary>True for a forwarded or tunneled request: a caller <c>Proxy-Authorization</c> never goes out.</summary>
        internal bool OmitsCallerProxyAuthorization => _kind != HopKind.Direct;

        /// <summary>True when the request-target is the absolute URI.</summary>
        internal bool IsForward => _kind == HopKind.Forward;

        /// <summary>The transport's own <c>Proxy-Authorization</c> value for the forward proxy, or null. Never logged.</summary>
        internal string ProxyAuthorization { get; }

        /// <summary>The kind only, never the credential.</summary>
        public override string ToString() => _kind.ToString();
    }
}
