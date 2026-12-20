using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Middleware;
using TurboHTTP.Testing;
using TurboHTTP.Unity.Mobile;

namespace TurboHTTP.Tests.Mobile
{
    /// <summary>
    /// #975: the adaptive handler records its one sample at the response head and forwards the body
    /// unwrapped; the detector reads only latency, timeout and success, so nothing waits for the body.
    /// </summary>
    [TestFixture]
    public class AdaptiveHeadSampleTests
    {
        [Test]
        public void StreamedBody_IsForwardedUnwrapped_AndSampledBeforeItIsRead()
        {
            AssertAsync.Run(async () =>
            {
                var detector = new NetworkQualityDetector();
                var inner = new CapturingHandler();
                var handler = new AdaptiveHandler(inner, detector, requestBytes: 10, started: TimeSpan.Zero);
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/stream"));
                var context = new RequestContext(request);
                var body = new MockResponseBodySource(new List<ReadOnlyMemory<byte>> { new byte[100], new byte[100] });

                await handler.OnResponseStartAsync(200, new HttpHeaders(), body, context);

                Assert.AreSame(body, inner.Body, "the body reaches the inner handler as it is, not wrapped");
                Assert.AreEqual(1, detector.GetSnapshot().SampleCount, "the sample is recorded at the head");
                Assert.IsTrue(detector.TryGetLatestSample(out var sample));
                Assert.IsTrue(sample.WasSuccess);
                Assert.IsFalse(sample.WasTimeout);
                Assert.IsFalse(sample.WasTransportFailure);
                Assert.AreEqual(sample.LatencyMs, sample.TotalDurationMs, "no body time is measured");
                Assert.AreEqual(10, sample.BytesTransferred, "a streamed body is not counted");

                await body.DisposeAsync();
                Assert.AreEqual(1, detector.GetSnapshot().SampleCount, "the body adds no sample");
            });
        }

        [Test]
        public void ErrorAfterHead_KeepsTheOneSuccessSample()
        {
            AssertAsync.Run(async () =>
            {
                var detector = new NetworkQualityDetector();
                var handler = new AdaptiveHandler(new CapturingHandler(), detector, requestBytes: 0, started: TimeSpan.Zero);
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/error"));
                var context = new RequestContext(request);

                await handler.OnResponseStartAsync(
                    200,
                    new HttpHeaders(),
                    new MockResponseBodySource(new List<ReadOnlyMemory<byte>> { new byte[100] }),
                    context);
                handler.OnResponseError(new UHttpException(new UHttpError(UHttpErrorType.NetworkError, "reset")), context);

                Assert.AreEqual(1, detector.GetSnapshot().SampleCount);
                Assert.IsTrue(detector.TryGetLatestSample(out var sample));
                Assert.IsTrue(sample.WasSuccess, "the status line arrived before the error");
                Assert.AreEqual(1d, detector.GetSnapshot().SuccessRatio);
            });
        }

        [Test]
        public void SingleSegmentBufferedBody_IsCountedAtTheHead()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new MockTransport(HttpStatusCode.OK, new HttpHeaders(), new byte[1000]);
                var detector = new NetworkQualityDetector();
                var pipeline = new TestInterceptorPipeline(
                    new IHttpInterceptor[] { new AdaptiveInterceptor(new AdaptivePolicy { Enable = true }, detector) },
                    transport);
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/small"));

                using var response = await pipeline.ExecuteAsync(request, new RequestContext(request));

                Assert.AreEqual(1000, response.Body.Length);
                Assert.AreEqual(1, detector.GetSnapshot().SampleCount);
                Assert.IsTrue(detector.TryGetLatestSample(out var sample));
                Assert.AreEqual(1000, sample.BytesTransferred);
                Assert.IsTrue(sample.WasSuccess);
            });
        }

        [Test]
        public void DecodedBody_IsDeliveredWhole_AndSampledOnce()
        {
            AssertAsync.Run(async () =>
            {
                var payload = new byte[64 * 1024];
                for (var i = 0; i < payload.Length; i++)
                    payload[i] = (byte)('a' + (i * 7 % 26));
                var headers = new HttpHeaders();
                headers.Set("Content-Encoding", "gzip");
                var transport = new MockTransport(HttpStatusCode.OK, headers, Gzip(payload));
                var detector = new NetworkQualityDetector();
                var pipeline = new TestInterceptorPipeline(
                    new IHttpInterceptor[]
                    {
                        new AdaptiveInterceptor(new AdaptivePolicy { Enable = true }, detector),
                        new DecompressionInterceptor()
                    },
                    transport);
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/large.json"));

                using var response = await pipeline.ExecuteAsync(request, new RequestContext(request));

                Assert.AreEqual(payload.Length, response.Body.Length, "the body is decoded");
                Assert.AreEqual(1, detector.GetSnapshot().SampleCount);
                Assert.IsTrue(detector.TryGetLatestSample(out var sample));
                Assert.IsTrue(sample.WasSuccess);
            });
        }

        private static byte[] Gzip(byte[] input)
        {
            using (var stream = new MemoryStream())
            {
                using (var gzip = new GZipStream(stream, CompressionLevel.Fastest, leaveOpen: true))
                    gzip.Write(input, 0, input.Length);
                return stream.ToArray();
            }
        }

        private sealed class CapturingHandler : IHttpHandler
        {
            public IResponseBodySource Body { get; private set; }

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
            }
        }
    }
}
