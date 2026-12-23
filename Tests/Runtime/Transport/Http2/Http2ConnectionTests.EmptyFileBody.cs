using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Files;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// An empty file body on HTTP/2 (#1769): a file that grew since the body was created fails the send
    /// before HEADERS; an unchanged one is sent as any empty body.
    /// </summary>
    public partial class Http2ConnectionTests
    {
        [Test]
        public void EmptyFileBody_Unchanged_SendsTheHeadersOfAnEmptyBody()
        {
            AssertAsync.Run(async () =>
            {
                var path = CreateEmptyBodyFile();
                try
                {
                    var uri = new Uri("https://test.example.com/upload");
                    var expected = await SendAndReadHeadersAsync(new UHttpRequest(HttpMethod.POST, uri));
                    var actual = await SendAndReadHeadersAsync(
                        new UHttpRequest(HttpMethod.POST, uri).WithFileBody(path));

                    Assert.AreEqual(expected.Flags, actual.Flags);
                    Assert.IsTrue(actual.HasFlag(Http2FrameFlags.EndStream));
                    Assert.AreEqual(expected.StreamId, actual.StreamId);
                    Assert.AreEqual(
                        expected.Payload.Take(expected.Length).ToArray(),
                        actual.Payload.Take(actual.Length).ToArray());
                }
                finally
                {
                    File.Delete(path);
                }
            });
        }

        [Test]
        public void EmptyFileBody_FileGrew_FailsWithIOExceptionBeforeHeaders_ConnectionStaysUsable()
        {
            AssertAsync.Run(async () =>
            {
                var path = CreateEmptyBodyFile();
                try
                {
                    using var cts = new CancellationTokenSource(10000);
                    var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                    var serverCodec = new Http2FrameCodec(serverStream);
                    // One stream slot: a slot the failed request kept would block the next request.
                    await SendMaxConcurrentStreamsAndAwaitAckAsync(serverCodec, 1, cts.Token);
                    var uri = new Uri("https://test.example.com/upload");
                    var request = new UHttpRequest(HttpMethod.POST, uri).WithFileBody(path);
                    File.WriteAllBytes(path, new byte[] { 1 });

                    var failure = await CatchDispatchFailureAsync(
                        conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask(), cts.Token);

                    Assert.IsInstanceOf<UHttpException>(failure, failure.ToString());
                    Assert.IsNotInstanceOf<Http2RetryableRequestException>(failure);
                    var error = ((UHttpException)failure).HttpError;
                    Assert.AreEqual(UHttpErrorType.InvalidRequest, error.Type);
                    Assert.IsInstanceOf<Http11RequestException>(error.InnerException);
                    Assert.IsInstanceOf<IOException>(error.InnerException.InnerException);

                    // The failed request wrote no frame and used no stream id: the next one is stream 1.
                    var next = new UHttpRequest(HttpMethod.GET, uri);
                    var nextTask = conn.SendRequestAsync(next, new RequestContext(next), cts.Token).AsTask();
                    var headers = await serverCodec.ReadFrameAsync(16384, cts.Token);
                    Assert.AreEqual(Http2FrameType.Headers, headers.Type);
                    Assert.AreEqual(1, headers.StreamId);

                    conn.Dispose();
                    await CatchDispatchFailureAsync(nextTask, cts.Token);
                }
                finally
                {
                    File.Delete(path);
                }
            });
        }

        [Test]
        public void EmptyFactoryBody_OpensNoSession()
        {
            AssertAsync.Run(async () =>
            {
                int opens = 0;
                var headers = await SendAndReadHeadersAsync(
                    new UHttpRequest(HttpMethod.POST, new Uri("https://test.example.com/upload")).WithBodyFactory(
                        _ =>
                        {
                            Interlocked.Increment(ref opens);
                            return new ValueTask<Stream>(new MemoryStream());
                        },
                        contentLength: 0));

                Assert.IsTrue(headers.HasFlag(Http2FrameFlags.EndStream));
                Assert.AreEqual(0, Volatile.Read(ref opens));
            });
        }

        private async Task<Http2Frame> SendAndReadHeadersAsync(UHttpRequest request)
        {
            using var cts = new CancellationTokenSource(10000);
            var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
            var responseTask = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
            var headers = await new Http2FrameCodec(serverStream).ReadFrameAsync(16384, cts.Token);
            Assert.AreEqual(Http2FrameType.Headers, headers.Type);

            conn.Dispose();
            await CatchDispatchFailureAsync(responseTask, cts.Token);
            return headers;
        }

        private static string CreateEmptyBodyFile()
        {
            var path = Path.Combine(TestTempPath.Root, "h2-empty-body-" + Guid.NewGuid().ToString("N") + ".log");
            File.WriteAllBytes(path, Array.Empty<byte>());
            return path;
        }
    }
}
