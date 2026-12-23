using System;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// One HTTP/1.1 response read with the code the transport runs (#673): the head by
    /// <see cref="Http11ResponseParser.ParseHeadAsync(Stream, HttpMethod, CancellationToken, RequestContext)"/>,
    /// then the body and trailers by <see cref="Http11ResponseBodySource"/>, copied out of the pooled buffers.
    /// </summary>
    internal sealed class Http11TestResponse
    {
        private Http11TestResponse(ParsedResponseHead head, byte[] body, HttpHeaders trailers)
        {
            StatusCode = head.StatusCode;
            Headers = head.Headers;
            KeepAlive = head.KeepAlive;
            Body = body;
            Trailers = trailers;
        }

        public int StatusCode { get; }

        public HttpHeaders Headers { get; }

        public bool KeepAlive { get; }

        public ReadOnlyMemory<byte> Body { get; }

        public HttpHeaders Trailers { get; }

        /// <summary>Reads a response from Latin-1 text: every char below U+0100 is one octet on the wire.</summary>
        internal static async Task<Http11TestResponse> ReadAsync(string wire, HttpMethod method = HttpMethod.GET)
        {
            using var stream = new MemoryStream(EncodingHelper.Latin1.GetBytes(wire), writable: false);
            return await ReadAsync(stream, method).ConfigureAwait(false);
        }

        /// <summary>
        /// Reads a response. The body source reports a fault through the shared mapping; this checks that mapping and
        /// rethrows the fault itself, so a test names one exception type whether the head or the body is at fault.
        /// </summary>
        internal static async Task<Http11TestResponse> ReadAsync(
            Stream stream,
            HttpMethod method = HttpMethod.GET)
        {
            using var head = await Http11ResponseParser.ParseHeadAsync(stream, method, CancellationToken.None)
                .ConfigureAwait(false);
            // No connection to settle: the body source runs over the head's reader alone (#675).
            await using var source = new Http11ResponseBodySource(
                head, settleConnection: null, settleState: null, CancellationToken.None, TimeSpan.FromSeconds(30));
            try
            {
                var body = new MemoryStream();
                var buffer = new byte[4096];
                int read;
                while ((read = await source.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false)) > 0)
                    body.Write(buffer, 0, read);

                var trailers = await source.GetTrailersAsync(CancellationToken.None).ConfigureAwait(false);
                return new Http11TestResponse(head, body.ToArray(), trailers);
            }
            catch (UHttpException ex) when (ex.HttpError.InnerException is IOException ||
                                            ex.HttpError.InnerException is Http11ResponseException)
            {
                bool overLimit = ex.HttpError.InnerException is Http11ResponseException { Kind: Http11FailureKind.LimitExceeded };
                Assert.AreEqual(overLimit ? UHttpErrorType.LimitExceeded : UHttpErrorType.NetworkError, ex.HttpError.Type);
                ExceptionDispatchInfo.Capture(ex.HttpError.InnerException).Throw();
                throw;
            }
        }

        /// <summary>The size the production reader (<see cref="BufferedStreamReader.ReadChunkSizeAsync"/>) decodes from one chunk-size line.</summary>
        internal static async Task<long> ReadChunkSizeAsync(string sizeLine)
        {
            using var reader = new BufferedStreamReader(
                new MemoryStream(EncodingHelper.Latin1.GetBytes(sizeLine + "\r\n"), writable: false));
            reader.BeginBody();
            return await reader.ReadChunkSizeAsync(CancellationToken.None, HttpFieldSyntax.MaxChunkSizeLineLength)
                .ConfigureAwait(false);
        }
    }
}
