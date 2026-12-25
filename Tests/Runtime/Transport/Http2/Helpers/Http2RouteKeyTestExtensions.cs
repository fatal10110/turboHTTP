using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Internal;
using TurboHTTP.Transport.Tcp;

// Declared in TurboHTTP.Tests for the same reason as Http2TestConveniences.
namespace TurboHTTP.Tests
{
    /// <summary>
    /// The <see cref="Http2ConnectionManager"/> and <see cref="Http2HandOff"/> calls by host and port, for tests
    /// that name one origin and at most one proxy. Each only builds the <see cref="RouteKey"/> (#737).
    /// </summary>
    internal static class Http2RouteKeyTestExtensions
    {
        /// <summary>The direct route, or the tunnel through the proxy when <paramref name="proxyKeyHost"/> is set.</summary>
        public static RouteKey Route(string host, int port, string proxyKeyHost, int proxyPort) =>
            proxyKeyHost == null ? RouteKey.Direct(host, port) : RouteKey.Tunnel(host, port, proxyKeyHost, proxyPort);

        public static bool RequiresHttp11(this Http2ConnectionManager manager, string host, int port) =>
            manager.RequiresHttp11(RouteKey.Direct(host, port));

        public static void RememberHttp11Required(this Http2ConnectionManager manager, string host, int port) =>
            manager.RememberHttp11Required(RouteKey.Direct(host, port));

        public static Http2Connection GetIfExists(this Http2ConnectionManager manager, string host, int port) =>
            manager.GetIfExists(RouteKey.Direct(host, port));

        public static Http2Connection GetIfExists(
            this Http2ConnectionManager manager,
            string host,
            int port,
            out Http2ConnectionManager.ExtraDialClaim extraDial) =>
            manager.GetIfExists(RouteKey.Direct(host, port), out extraDial);

        public static Http2Connection GetIfExists(
            this Http2ConnectionManager manager,
            string host,
            int port,
            string proxyKeyHost,
            int proxyPort,
            out Http2ConnectionManager.ExtraDialClaim extraDial) =>
            manager.GetIfExists(RouteKey.Tunnel(host, port, proxyKeyHost, proxyPort), out extraDial);

        public static bool HasConnection(this Http2ConnectionManager manager, string host, int port) =>
            manager.HasConnection(RouteKey.Direct(host, port));

        public static bool HasConnection(
            this Http2ConnectionManager manager, string host, int port, string proxyKeyHost, int proxyPort) =>
            manager.HasConnection(RouteKey.Tunnel(host, port, proxyKeyHost, proxyPort));

        public static Task<bool> ClaimOrJoinColdDial(
            this Http2ConnectionManager manager,
            string host,
            int port,
            out Http2ConnectionManager.ColdDialClaim coldDial) =>
            manager.ClaimOrJoinColdDial(RouteKey.Direct(host, port), out coldDial);

        public static ValueTask<Http2Connection> GetOrCreateAsync(
            this Http2ConnectionManager manager, string host, int port, Stream stream, CancellationToken ct) =>
            manager.GetOrCreateAsync(RouteKey.Direct(host, port), stream, ct);

        public static ValueTask<Http2Connection> GetOrCreateAsync(
            this Http2ConnectionManager manager,
            string host,
            int port,
            string proxyKeyHost,
            int proxyPort,
            Stream stream,
            CancellationToken ct) =>
            manager.GetOrCreateAsync(RouteKey.Tunnel(host, port, proxyKeyHost, proxyPort), stream, ct);

        public static Task<Http2Connection> PublishAsync(
            this Http2HandOff handOff,
            ConnectionLease lease,
            bool holdPermitUntilPublished,
            string host,
            int port,
            string proxyKeyHost,
            int proxyPort,
            Http2ConnectionManager.ExtraDialClaim extraDial,
            Http2ConnectionManager.ColdDialClaim coldDial,
            UHttpRequest request,
            RequestContext context,
            CancellationToken ct) =>
            handOff.PublishAsync(
                lease,
                holdPermitUntilPublished,
                Route(host, port, proxyKeyHost, proxyPort),
                extraDial,
                coldDial,
                request,
                context,
                ct);
    }
}
