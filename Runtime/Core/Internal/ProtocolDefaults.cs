namespace TurboHTTP.Core.Internal
{
    /// <summary>
    /// Wire values every protocol path sends by default. They live in Core because HTTP/1.1, HTTP/2
    /// (Transport) and the Unity module all need them and may share only Core (#632, #730).
    /// </summary>
    internal static class ProtocolDefaults
    {
        /// <summary>
        /// The default User-Agent product (RFC 9110 Section 10.1.5: <c>product = token ["/" version]</c>),
        /// sent when the caller set none. Its version is a wire value of its own, not the package version.
        /// </summary>
        internal const string UserAgentProduct = "TurboHTTP/1.0";
    }
}
