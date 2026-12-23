using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #714: a request is sent before the server answered the HTTP/2 preface. A connection that fails before
    /// the server's SETTINGS stays a failed dial: the request that dialed it fails with the cause and is not
    /// replayed, and the requests that joined it find another connection.
    /// </summary>
    public partial class RawSocketTransportHttp2ConnectionManagementTests
    {
        public enum BadPeer
        {
            ClosesAtOnce,
            ClosesAfterTheRequest,
            SpeaksHttp11
        }

        [TestCase(BadPeer.ClosesAtOnce)]
        [TestCase(BadPeer.ClosesAfterTheRequest)]
        [TestCase(BadPeer.SpeaksHttp11)]
        public void EarlyRequest_PeerFailsThePreface_DialingRequestFailsWithTheCause_NotReplayed(BadPeer kind)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = new Harness();
                harness.AddIdleConnection(NeverServed, null, cts.Token, async (server, ct) =>
                {
                    if (kind == BadPeer.SpeaksHttp11)
                    {
                        var reply = Encoding.ASCII.GetBytes("HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\n\r\n");
                        await server.WriteAsync(reply, 0, reply.Length, ct);
                        await ReadEarlyRequestsAsync(server, 1, new List<string>(), ct);
                        return;
                    }

                    if (kind == BadPeer.ClosesAfterTheRequest)
                        await ReadEarlyRequestsAsync(server, 1, new List<string>(), ct);
                    server.Dispose();
                });

                // A replay would find this one.
                int spareRequests = 0;
                AddRespondingConnection(harness, _ => Interlocked.Increment(ref spareRequests), cts.Token);

                var failure = await CaptureAsync(() => harness.SendAsync(HttpMethod.GET, "/a", null, cts.Token));

                Assert.IsInstanceOf<UHttpException>(failure, failure?.ToString());
                Assert.IsNotInstanceOf<Http2RetryableRequestException>(failure, "a failed dial is not a replayable request");
                var error = ((UHttpException)failure).HttpError;
                Assert.AreEqual(UHttpErrorType.NetworkError, error.Type, failure.ToString());
                if (kind == BadPeer.SpeaksHttp11)
                    Assert.IsInstanceOf<Http2ProtocolException>(error.InnerException, failure.ToString());
                Assert.AreEqual(0, Volatile.Read(ref spareRequests));
                Assert.IsFalse(harness.Transport.HasHttp2Connection(Host, Port), "the failed connection was evicted");
            });
        }

        [Test]
        public void EarlyRequest_PeerFailsThePreface_JoinedRequestsMoveOn_AndThePostWasNeverSentToIt()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = new Harness();
                var close = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var sentToBadPeer = new List<string>();
                var bothSent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                harness.AddIdleConnection(NeverServed, null, cts.Token, async (server, ct) =>
                {
                    await ReadEarlyRequestsAsync(server, 2, sentToBadPeer, ct);
                    bothSent.TrySetResult(true);
                    await close.Task;
                    server.Dispose();
                });

                var served = new List<string>();
                for (int i = 0; i < 2; i++)
                {
                    AddRespondingConnection(harness, path =>
                    {
                        lock (served)
                            served.Add(path);
                    }, cts.Token);
                }

                var dialing = harness.SendAsync(HttpMethod.GET, "/dialing", null, cts.Token);
                await WaitForConditionAsync(() => harness.Transport.HasHttp2Connection(Host, Port), cts.Token);

                // The POST could not be replayed once sent, so it waits; the GET goes out on the new connection.
                var post = harness.SendAsync(HttpMethod.POST, "/post", "body", cts.Token);
                var get = harness.SendAsync(HttpMethod.GET, "/get", null, cts.Token);
                await bothSent.Task;
                Assert.IsFalse(post.IsCompleted);
                close.TrySetResult(true);

                await AssertOkAsync(post);
                await AssertOkAsync(get);
                // The dialing request fails with the cause, or falls back to a spare that one of the others
                // published first.
                var failure = await CaptureAsync(() => dialing);
                if (failure != null)
                    Assert.IsInstanceOf<UHttpException>(failure, failure.ToString());

                CollectionAssert.AreEquivalent(new[] { "/dialing", "/get" }, sentToBadPeer);
                lock (served)
                    CollectionAssert.IsSubsetOf(new[] { "/post", "/get" }, served);
            });
        }

        private static Task NeverServed(Http2FrameCodec codec, Stream server, CancellationToken ct) => Task.CompletedTask;

        private static void AddRespondingConnection(Harness harness, Action<string> onRequest, CancellationToken token) =>
            harness.AddIdleConnection((codec, ct) => ServeAsync(codec, (c, request) =>
            {
                onRequest(request.Path);
                return RespondAsync(c, request, ct);
            }, ct), token);

        /// <summary>Reads the client preface and the paths of the first requests; answers nothing.</summary>
        private static async Task ReadEarlyRequestsAsync(
            Stream server, int count, List<string> paths, CancellationToken ct)
        {
            var preface = new byte[Http2Constants.ConnectionPreface.Length];
            int read = 0;
            while (read < preface.Length)
            {
                int n = await server.ReadAsync(preface, read, preface.Length - read, ct);
                if (n == 0)
                    throw new IOException("closed before the preface");
                read += n;
            }

            var codec = new Http2FrameCodec(server);
            var decoder = new HpackDecoder();
            var partial = new Dictionary<int, ObservedRequest>();
            for (int i = 0; i < count; i++)
                paths.Add((await ReadRequestAsync(codec, decoder, partial, ct)).Path);
        }
    }
}
