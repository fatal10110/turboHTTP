using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2.Helpers
{
    internal static class Http2ConnectionTestExtensions
    {
        /// <summary>
        /// <see cref="Http2Connection.InitializeAsync"/>, then waits until the server's ACK of the client
        /// SETTINGS was handled: InitializeAsync itself does not wait for the server (#714). A connection that
        /// failed before the ACK throws, with the handshake failure when there is one.
        /// </summary>
        public static async Task InitializeAndAwaitSettingsAckAsync(this Http2Connection connection, CancellationToken ct)
        {
            await connection.InitializeAsync(ct).ConfigureAwait(false);
            if (!await connection.SettingsAcknowledged.ConfigureAwait(false))
            {
                throw new UHttpException(connection.HandshakeFailure ?? new UHttpError(
                    UHttpErrorType.NetworkError, "the connection failed before the SETTINGS ACK"));
            }
        }

        public static ValueTask<UHttpResponse> SendRequestAsync(
            this Http2Connection connection,
            UHttpRequest request,
            RequestContext context,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask<UHttpResponse>(
                TransportDispatchHelper.CollectResponseAsync(
                    connection.DispatchAsync,
                    request,
                    context,
                    cancellationToken));
        }

        public static ValueTask<UHttpStreamingResponse> SendStreamingRequestAsync(
            this Http2Connection connection,
            UHttpRequest request,
            RequestContext context,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask<UHttpStreamingResponse>(
                StreamingDispatchBridge.CollectResponseAsync(
                    connection.DispatchAsync,
                    request,
                    context,
                    cancellationToken));
        }
    }

    internal sealed class NoOpHttpHandler : IHttpHandler
    {
        internal static readonly NoOpHttpHandler Instance = new NoOpHttpHandler();

        private NoOpHttpHandler()
        {
        }

        public void OnRequestStart(UHttpRequest request, RequestContext context)
        {
        }

        public ValueTask OnResponseStartAsync(
            int statusCode,
            HttpHeaders headers,
            IResponseBodySource body,
            RequestContext context)
        {
            body?.Abort();
            return default;
        }

        public void OnResponseError(UHttpException error, RequestContext context)
        {
        }
    }
}
