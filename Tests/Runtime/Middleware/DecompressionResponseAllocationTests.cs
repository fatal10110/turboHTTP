#if NETCOREAPP
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Middleware;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// Allocation gate for #775: a small compressed response, streamed as the transports deliver it, allocates no
    /// input buffer of its own (8 KB before) and no array to parse a single <c>Content-Encoding</c> token.
    /// </summary>
    [TestFixture]
    public sealed class DecompressionResponseAllocationTests
    {
        private const int WireBytes = 400;

        // Below the old 8 KB input array alone, and well above what the decode itself allocates.
        private const long MaxBytesPerResponse = 4 * 1024;

        [TestCase("gzip")]
        [TestCase("deflate")]
        public void SmallStreamedResponse_AllocatesNoInputBuffer(string coding)
        {
            var (wire, payload) = CreateResponse(coding);
            var decoded = BytesPerResponse(wire, coding, payload.Length);
            var identity = BytesPerResponse(wire, "identity", wire.Length);
            TestContext.WriteLine(
                $"{coding}, {wire.Length} wire bytes, {payload.Length} decoded: {decoded} B per response; " +
                $"the same response passed through undecoded: {identity} B");

            Assert.Less(decoded, MaxBytesPerResponse);
        }

        private static long BytesPerResponse(byte[] wire, string coding, int expectedBytes)
        {
            using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://a.test/small"));
            var context = new RequestContext(request);
            var headers = new HttpHeaders();
            headers.Set("Content-Encoding", coding);
            headers.Set("Content-Length", wire.Length.ToString());
            var chunks = new[] { new ReadOnlyMemory<byte>(wire) };
            var consumer = new ReadingHandler();

            return ThreadAllocations.PerRun(() =>
            {
                var handler = new DecompressionHandler(consumer, 1024 * 1024);
                handler.OnRequestStart(request, context);
                var body = new MockResponseBodySource(chunks, wire.Length, HttpHeaders.Empty);
                if (!handler.OnResponseStartAsync(200, headers, body, context).IsCompletedSuccessfully)
                    throw new InvalidOperationException("the response must complete synchronously to be measured");
                if (consumer.BytesRead != expectedBytes)
                    throw new InvalidOperationException($"read {consumer.BytesRead} of {expectedBytes} bytes");
            });
        }

        private static (byte[] Wire, byte[] Payload) CreateResponse(string coding)
        {
            // A JSON-like body that compresses to about 400 bytes, the response of the issue.
            var payload = new List<byte>();
            var random = new Random(775);
            byte[] wire;
            do
            {
                payload.AddRange(System.Text.Encoding.ASCII.GetBytes($"{{\"id\":{random.Next()},\"name\":\"item\"}},"));
                wire = Compress(payload.ToArray(), coding);
            }
            while (wire.Length < WireBytes);

            return (wire, payload.ToArray());
        }

        private static byte[] Compress(byte[] payload, string coding)
        {
            using var output = new MemoryStream();
            using (var encoder = coding == "gzip"
                ? (Stream)new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true)
                : new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
            {
                encoder.Write(payload, 0, payload.Length);
            }

            return output.ToArray();
        }

        private sealed class ReadingHandler : IHttpHandler
        {
            private readonly byte[] _buffer = new byte[16 * 1024];

            internal int BytesRead { get; private set; }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public async ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                BytesRead = 0;
                int read;
                while ((read = await body.ReadAsync(_buffer, CancellationToken.None).ConfigureAwait(false)) > 0)
                    BytesRead += read;

                await body.DisposeAsync().ConfigureAwait(false);
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                throw error;
            }
        }
    }
}
#endif
