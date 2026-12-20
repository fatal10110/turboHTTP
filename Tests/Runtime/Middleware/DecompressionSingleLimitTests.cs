using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Middleware;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// #773: the decompression handler has one size limit, the decoded-size limit of the interceptor. The same value
    /// caps a known compressed length before decoding and the decoded bytes of buffered and streamed bodies, and every
    /// failure is a non-retryable <see cref="UHttpErrorType.LimitExceeded"/> whose message names the limit.
    /// <c>automaticDecompression: false</c> is a real setting: the coded body passes through untouched.
    /// </summary>
    [TestFixture]
    public sealed class DecompressionSingleLimitTests
    {
        private const long Limit = 1024;

        [Test]
        public void KnownCompressedLengthOverTheLimit_FailsBeforeDecoding_NamingTheLimit()
        {
            AssertAsync.Run(async () =>
            {
                // Incompressible input: the gzip wire bytes are larger than the limit.
                var wire = Gzip(Noise(4096));
                Assert.Greater(wire.Length, Limit);
                var source = new MockResponseBodySource(Chunks(wire), wire.Length, HttpHeaders.Empty);
                var capture = await StartAsync(source).ConfigureAwait(false);

                AssertLimitFailure(capture.Error, "Compressed response body exceeded the maximum size");
                Assert.IsNull(capture.Body, "an oversized compressed body is never forwarded");
                Assert.AreEqual(1, source.AbortCount, "the oversized body is aborted");
            });
        }

        [Test]
        public void StreamedDecodedBodyOverTheLimit_FailsMidRead_NamingTheLimit()
        {
            AssertAsync.Run(async () =>
            {
                // Compressible input: the wire bytes fit the limit, the decoded bytes do not.
                var wire = Gzip(new byte[64 * 1024]);
                Assert.Less(wire.Length, Limit);
                var source = new MockResponseBodySource(Chunks(wire), wire.Length, HttpHeaders.Empty);
                var capture = await StartAsync(source).ConfigureAwait(false);
                Assert.IsNull(capture.Error, capture.Error?.ToString());
                Assert.IsNotNull(capture.Body, "a streamed body is forwarded before it is decoded");

                long delivered = 0;
                UHttpException failure = null;
                var buffer = new byte[256];
                try
                {
                    while (true)
                    {
                        var read = await capture.Body.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false);
                        if (read == 0)
                            break;

                        delivered += read;
                    }
                }
                catch (UHttpException ex)
                {
                    failure = ex;
                }
                finally
                {
                    await capture.Body.DisposeAsync().ConfigureAwait(false);
                }

                AssertLimitFailure(failure, "Response decompression exceeded the maximum size");
                Assert.LessOrEqual(delivered, Limit, "no decoded byte past the limit reaches the caller");
            });
        }

        [Test]
        public void BufferedDecodedBodyOverTheLimit_ThroughTheClient_FailsNamingTheLimit()
        {
            AssertAsync.Run(async () =>
            {
                var wire = Gzip(new byte[64 * 1024]);
                using var client = CreateClient(new DecompressionInterceptor(maxDecompressedBodySizeBytes: Limit), wire);

                UHttpException failure = null;
                try
                {
                    using var response = await client.Get("https://example.test/coded").SendBufferedAsync();
                }
                catch (UHttpException ex)
                {
                    failure = ex;
                }

                AssertLimitFailure(failure, "Response decompression exceeded the maximum size");
            });
        }

        [Test]
        public void AutomaticDecompressionDisabled_PassesTheCodedBodyThrough()
        {
            AssertAsync.Run(async () =>
            {
                var wire = Gzip(new byte[64 * 1024]);
                string acceptEncoding = "unset";
                using var client = CreateClient(
                    new DecompressionInterceptor(automaticDecompression: false, maxDecompressedBodySizeBytes: Limit),
                    wire,
                    request => acceptEncoding = request.Headers.Get("Accept-Encoding"));

                using var response = await client.Get("https://example.test/coded").SendBufferedAsync();

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.IsNull(acceptEncoding, "a disabled interceptor adds no Accept-Encoding");
                Assert.AreEqual("gzip", response.Headers.Get("Content-Encoding"));
                CollectionAssert.AreEqual(wire, response.Body.ToArray(), "the coded bytes are not decoded");
            });
        }

        private static void AssertLimitFailure(UHttpException failure, string messagePrefix)
        {
            Assert.IsNotNull(failure, "Expected the response to fail.");
            Assert.AreEqual(UHttpErrorType.LimitExceeded, failure.HttpError.Type, failure.ToString());
            Assert.IsFalse(failure.HttpError.IsRetryable(), failure.ToString());
            StringAssert.Contains(messagePrefix, failure.HttpError.Message);
            StringAssert.Contains("(" + Limit + " bytes)", failure.HttpError.Message, "the message names the limit");
        }

        private static UHttpClient CreateClient(
            IHttpInterceptor decompression,
            byte[] wire,
            Action<UHttpRequest> onRequest = null)
        {
            var transport = new MockTransport((req, ctx, ct) =>
            {
                onRequest?.Invoke(req);
                var headers = new HttpHeaders();
                headers.Set("Content-Encoding", "gzip");
                return Task.FromResult(new UHttpResponse(HttpStatusCode.OK, headers, wire, ctx.Elapsed, req));
            });

            var options = new UHttpClientOptions { Transport = transport, DisposeTransport = true };
            options.Interceptors.Add(decompression);
            return new UHttpClient(options);
        }

        private static async Task<CapturingHandler> StartAsync(IResponseBodySource source)
        {
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/coded"));
            var context = new RequestContext(request);
            var capture = new CapturingHandler();
            var handler = new DecompressionHandler(capture, Limit, CancellationToken.None);
            var headers = new HttpHeaders();
            headers.Set("Content-Encoding", "gzip");
            handler.OnRequestStart(request, context);
            await handler.OnResponseStartAsync((int)HttpStatusCode.OK, headers, source, context).ConfigureAwait(false);
            return capture;
        }

        private static List<ReadOnlyMemory<byte>> Chunks(byte[] wire)
        {
            var chunks = new List<ReadOnlyMemory<byte>>();
            for (var offset = 0; offset < wire.Length; offset += 128)
                chunks.Add(new ReadOnlyMemory<byte>(wire, offset, Math.Min(128, wire.Length - offset)));

            return chunks;
        }

        private static byte[] Noise(int length)
        {
            var bytes = new byte[length];
            uint state = 2463534242u;
            for (var i = 0; i < bytes.Length; i++)
            {
                state ^= state << 13;
                state ^= state >> 17;
                state ^= state << 5;
                bytes[i] = (byte)state;
            }

            return bytes;
        }

        private static byte[] Gzip(byte[] input)
        {
            using var stream = new MemoryStream();
            using (var gzip = new GZipStream(stream, CompressionLevel.Fastest, leaveOpen: true))
                gzip.Write(input, 0, input.Length);

            return stream.ToArray();
        }

        private sealed class CapturingHandler : IHttpHandler
        {
            internal IResponseBodySource Body { get; private set; }

            internal UHttpException Error { get; private set; }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                Body = body;
                return default;
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                Error = error;
            }
        }
    }
}
