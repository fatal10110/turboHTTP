using TurboHTTP.Core;

namespace TurboHTTP.Transport.Tls
{
    /// <summary>
    /// Identity of the TLS providers TurboHTTP ships (#933). Code that must know which provider ran a
    /// handshake (the SslStream viability diagnostics) asks this property, never
    /// <see cref="ITlsProvider.ProviderName"/>: a third-party provider (accepted through
    /// <c>WebSocketConnectionOptions.TlsProvider</c>) may report any name and never counts as a
    /// built-in one.
    /// </summary>
    internal interface IBuiltInTlsProvider
    {
        /// <summary>The backend this provider implements: never <see cref="TlsBackend.Auto"/>.</summary>
        TlsBackend Backend { get; }
    }
}
