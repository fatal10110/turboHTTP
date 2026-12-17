using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// Request trailers on HTTP/2: the trailer field names only fields that can be sent (RFC 9110
    /// Section 6.5.1, #635), and a throwing trailer provider is the caller's non-retryable fault (#1397).
    /// </summary>
    public partial class Http2ConnectionTests
    {
        [Test]
        public void RequestTrailers_ProhibitedDeclaredName_IsNotAnnounced()
        {
            AssertAsync.Run(async () =>
            {
                var fields = await SendAndDecodeRequestHeadersAsync(new[] { "X-Checksum", "Content-Length" });

                var trailer = fields.Where(f => f.Name == "trailer").Select(f => f.Value).ToList();
                CollectionAssert.AreEqual(new[] { "X-Checksum" }, trailer);
            });
        }

        [Test]
        public void RequestTrailers_OnlyProhibitedDeclaredNames_SendNoTrailerField()
        {
            AssertAsync.Run(async () =>
            {
                var fields = await SendAndDecodeRequestHeadersAsync(new[] { "Host", "Authorization" });

                Assert.IsFalse(fields.Any(f => f.Name == "trailer"));
            });
        }

        [Test]
        public void RequestTrailers_ThrowingProvider_IsInvalidRequest_BodyOpenedOnce()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);
                var boom = new InvalidOperationException("trailer provider boom");
                int opens = 0;
                var request = new UHttpRequest(HttpMethod.POST, new Uri("https://test.example.com/upload"))
                    .WithBodyFactory(
                        _ =>
                        {
                            Interlocked.Increment(ref opens);
                            return new ValueTask<Stream>(new MemoryStream(Encoding.ASCII.GetBytes("abc"), writable: false));
                        },
                        contentLength: 3)
                    .WithRequestTrailers(new[] { "X-Checksum" }, () => throw boom);
                var responseTask = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();

                var headers = await serverCodec.ReadFrameAsync(16384, cts.Token);
                Assert.AreEqual(Http2FrameType.Headers, headers.Type);

                var failure = await CatchDispatchFailureAsync(responseTask, cts.Token);

                AssertTrailerProviderFault(failure, boom);
                Assert.AreEqual(1, Volatile.Read(ref opens));
                conn.Dispose();
            });
        }

        [Test]
        public void RequestTrailers_ThrowingProviderAfterConnectionClosed_IsNeverRetryable()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, _, _) = await CreateInitializedConnectionAsync(cts.Token);
                var boom = new InvalidOperationException("trailer provider boom");
                int opens = 0;
                var request = new UHttpRequest(HttpMethod.POST, new Uri("https://test.example.com/upload"))
                    .WithBodyFactory(
                        _ =>
                        {
                            Interlocked.Increment(ref opens);
                            return new ValueTask<Stream>(new MemoryStream(Encoding.ASCII.GetBytes("abc"), writable: false));
                        },
                        contentLength: 3)
                    .WithRequestTrailers(
                        new[] { "X-Checksum" },
                        () =>
                        {
                            // The connection closes while the request is still being sent (#1397).
                            conn.Dispose();
                            throw boom;
                        });
                var responseTask = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();

                var failure = await CatchDispatchFailureAsync(responseTask, cts.Token);

                AssertTrailerProviderFault(failure, boom);
                Assert.AreEqual(1, Volatile.Read(ref opens));
            });
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void ClassifyDispatchFailure_TrailerProviderFault_IsInvalidRequest_NeverReplayable(
            bool responseStarted,
            bool connectionClosed)
        {
            var boom = new InvalidOperationException("trailer provider boom");
            var fault = Http11RequestException.FromTrailerProvider(boom);

            var classified = Http2Connection.ClassifyDispatchFailure(fault, responseStarted, connectionClosed);

            AssertTrailerProviderFault(classified, boom);
        }

        private async Task<System.Collections.Generic.List<(string Name, string Value)>> SendAndDecodeRequestHeadersAsync(
            string[] declaredNames)
        {
            using var cts = new CancellationTokenSource(10000);
            var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
            var serverCodec = new Http2FrameCodec(serverStream);
            var request = new UHttpRequest(HttpMethod.POST, new Uri("https://test.example.com/upload"))
                .WithBody(Encoding.ASCII.GetBytes("abc"))
                .WithRequestTrailers(
                    declaredNames,
                    () =>
                    {
                        var trailers = new HttpHeaders();
                        trailers.Set("X-Checksum", "abc");
                        return trailers;
                    });
            var responseTask = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();

            var headers = await ReadHeaderBlockAsync(serverCodec, cts.Token);
            var fields = new HpackDecoder().Decode(headers.Block, 0, headers.Block.Length);

            conn.Dispose();
            try
            {
                await responseTask;
            }
            catch (Exception)
            {
                // The connection was closed under the request on purpose.
            }

            return fields;
        }

        private static async Task<Exception> CatchDispatchFailureAsync(Task responseTask, CancellationToken watchdog)
        {
            try
            {
                await WithWatchdog(responseTask, watchdog);
            }
            catch (Exception ex)
            {
                return ex;
            }

            Assert.Fail("Expected the trailer provider fault to fail the request.");
            return null;
        }

        private static void AssertTrailerProviderFault(Exception failure, Exception providerException)
        {
            Assert.IsInstanceOf<UHttpException>(failure, failure?.ToString());
            Assert.IsNotInstanceOf<Http2RetryableRequestException>(failure);
            var uhttp = (UHttpException)failure;
            Assert.AreEqual(UHttpErrorType.InvalidRequest, uhttp.HttpError.Type, failure.ToString());
            Assert.IsFalse(uhttp.HttpError.IsRetryable());
            var requestFault = uhttp.HttpError.InnerException as Http11RequestException;
            Assert.IsNotNull(requestFault, "the request fault is the cause");
            Assert.AreSame(providerException, requestFault.InnerException);
        }
    }
}
