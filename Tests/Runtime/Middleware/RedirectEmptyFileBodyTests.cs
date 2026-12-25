using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Files;
using TurboHTTP.Middleware;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// #1781: a body-preserving hop sends the received empty file, not a new empty body, so a file that grew since
    /// the first hop fails the send. The bytes of an unchanged empty file and the owner of the body stay the same.
    /// </summary>
    [TestFixture]
    public class RedirectEmptyFileBodyTests
    {
        private static readonly Uri Start = new Uri("https://a.test/start");

        private string _path;

        [SetUp]
        public void SetUp()
        {
            _path = Path.Combine(TestTempPath.Root, "redirect-empty-" + Guid.NewGuid().ToString("N") + ".log");
            File.WriteAllBytes(_path, Array.Empty<byte>());
        }

        [TearDown]
        public void TearDown() => File.Delete(_path);

        [TestCase(HttpMethod.POST, 307, 1)]
        [TestCase(HttpMethod.POST, 308, 1)]
        [TestCase(HttpMethod.PUT, 307, 2)]
        [TestCase(HttpMethod.PUT, 302, 1)]
        public void FileThatGrewAfterAHop_FailsTheNextHopBeforeItsHead(HttpMethod method, int status, int growsAfter)
        {
            using var request = new UHttpRequest(method, Start).WithFileBody(_path);
            var chain = new Chain(status, status);
            chain.AfterResponse = _ =>
            {
                if (chain.Requests.Count == growsAfter)
                    File.WriteAllBytes(_path, new byte[] { 1 });
            };

            var error = AssertAsync.ThrowsAsync<Http11RequestException>(() => chain.SendAsync(request));

            Assert.IsInstanceOf<IOException>(error.InnerException);
            Assert.AreEqual(growsAfter + 1, chain.Requests.Count);
            Assert.AreEqual(growsAfter, chain.Wire.Count, "the failed hop sent nothing");
        }

        [Test]
        public void FileThatGrewAfterTheFirstHop_FailsTheSendOverASocket()
        {
            AssertAsync.Run(async () =>
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                try
                {
                    var secondHop = RedirectOnceAsync(listener, () => File.WriteAllBytes(_path, new byte[] { 1 }));
                    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    using (var transport = new RawSocketTransport())
                    using (var request = new UHttpRequest(HttpMethod.POST, new Uri("http://127.0.0.1:" + port + "/")))
                    {
                        TestHelpers.AllowLoopbackCleartext(request);
                        request.WithFileBody(_path);
                        var pipeline = new TestInterceptorPipeline(
                            new IHttpInterceptor[] { new RedirectInterceptor() }, transport);

                        var error = await TestHelpers.AssertThrowsAsync<UHttpException>(async () =>
                        {
                            using var response = await pipeline.ExecuteAsync(request, new RequestContext(request));
                        });

                        var cause = error.HttpError.InnerException?.GetBaseException();
                        Assert.IsInstanceOf<IOException>(cause, error.ToString());
                        StringAssert.Contains(Path.GetFileName(_path), cause.Message);
                    }

                    Assert.AreEqual(string.Empty, await secondHop, "the hop sent nothing");
                }
                finally
                {
                    listener.Stop();
                }
            });
        }

        [TestCase(HttpMethod.POST)]
        [TestCase(HttpMethod.GET)]
        public void UnchangedEmptyFile_SendsTheBytesOfAnEmptyBodyOnEveryHop(HttpMethod method)
        {
            AssertAsync.Run(async () =>
            {
                using var withoutBody = new UHttpRequest(method, Start);
                using var request = new UHttpRequest(method, Start).WithFileBody(_path);
                var expected = new Chain(307, 308);
                var actual = new Chain(307, 308);

                await expected.SendAsync(withoutBody);
                await actual.SendAsync(request);

                Assert.AreEqual(3, actual.Wire.Count);
                CollectionAssert.AreEqual(expected.Wire, actual.Wire);
                foreach (var wire in actual.Wire)
                    Assert.AreEqual(method == HttpMethod.POST, wire.Contains("\r\nContent-Length: 0\r\n"), wire);

                // Every hop closed the file it checked: an exclusive open succeeds.
                using var exclusive = new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            });
        }

        // Trailers belong to the body, so the hop repeats them as it does for a body with content.
        [Test]
        public void EmptyFileWithTrailers_SendsTheTrailersOnTheHopToo()
        {
            AssertAsync.Run(async () =>
            {
                using var request = new UHttpRequest(HttpMethod.POST, Start)
                    .WithFileBody(_path)
                    .WithRequestTrailers(new[] { "X-Checksum" }, () =>
                    {
                        var trailers = new HttpHeaders();
                        trailers.Set("X-Checksum", "0");
                        return trailers;
                    });
                var chain = new Chain(307);

                await chain.SendAsync(request);

                Assert.AreEqual(2, chain.Wire.Count);
                foreach (var wire in chain.Wire)
                {
                    StringAssert.Contains("\r\nTrailer: X-Checksum\r\n", wire);
                    StringAssert.EndsWith("\r\n\r\n0\r\nX-Checksum: 0\r\n\r\n", wire);
                }
            });
        }

        [Test]
        public void ReceivedEmptyFile_IsReleasedByTheReceivedRequestOnly()
        {
            AssertAsync.Run(async () =>
            {
                using var request = new UHttpRequest(HttpMethod.POST, Start).WithFileBody(_path);
                var received = request.Content;
                var chain = new Chain(307, 308);

                await chain.SendAsync(request);

                foreach (var hop in chain.Bodies)
                    Assert.AreSame(received, hop);
                chain.Requests[2].Dispose();
                Assert.IsFalse(await IsReleasedAsync(received), "no hop owns the body");
                request.Dispose();
                Assert.IsTrue(await IsReleasedAsync(received));
            });
        }

        [Test]
        public void EmptyFilePutOnAHop_MovesToTheNextHop_AndIsReleasedAfterTheFinalOne()
        {
            AssertAsync.Run(async () =>
            {
                using var request = new UHttpRequest(HttpMethod.POST, Start);
                var chain = new Chain(307, 308);
                chain.BeforeSend = hop =>
                {
                    if (chain.Requests.Count == 2)
                        hop.WithFileBody(_path);
                };
                var releasedDuringTheChain = false;
                chain.AfterResponseAsync = async hop =>
                {
                    if (chain.Requests.Count == 3)
                        releasedDuringTheChain = await IsReleasedAsync(hop.Content);
                };

                await chain.SendAsync(request);

                Assert.IsInstanceOf<FileRequestBody>(chain.Bodies[1]);
                Assert.AreSame(chain.Bodies[1], chain.Bodies[2]);
                Assert.IsFalse(releasedDuringTheChain);
                Assert.IsTrue(await IsReleasedAsync(chain.Bodies[1]));
            });
        }

        [Test]
        public void HopThatDropsTheBody_DoesNotCheckTheFile()
        {
            AssertAsync.Run(async () =>
            {
                using var request = new UHttpRequest(HttpMethod.POST, Start).WithFileBody(_path);
                var chain = new Chain(303);
                chain.AfterResponse = _ => File.WriteAllBytes(_path, new byte[] { 1 });

                await chain.SendAsync(request);

                Assert.AreEqual(2, chain.Wire.Count);
                Assert.IsInstanceOf<EmptyRequestBody>(chain.Bodies[1]);
            });
        }

        [Test]
        public void BodyEmptyByConstruction_IsNotShared()
        {
            AssertAsync.Run(async () =>
            {
                using var request = new UHttpRequest(HttpMethod.POST, Start, body: Array.Empty<byte>());
                var chain = new Chain(307);

                await chain.SendAsync(request);

                Assert.IsInstanceOf<EmptyRequestBody>(chain.Bodies[1]);
            });
        }

        // The check a transport makes: a released body refuses to open its source.
        private static async Task<bool> IsReleasedAsync(UHttpRequestBody body)
        {
            try
            {
                using var session = await body.OpenReadSessionAsync(CancellationToken.None);
                return false;
            }
            catch (ObjectDisposedException)
            {
                return true;
            }
        }

        /// <summary>
        /// Answers the first request with a 307 after <paramref name="beforeRedirect"/>, then returns the
        /// next bytes the client sends on that connection: none when it closes it.
        /// </summary>
        private static async Task<string> RedirectOnceAsync(TcpListener listener, Action beforeRedirect)
        {
            using var server = await listener.AcceptTcpClientAsync();
            var stream = server.GetStream();
            var head = new StringBuilder();
            var buffer = new byte[4096];
            while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                var read = await stream.ReadAsync(buffer, 0, buffer.Length);
                if (read == 0)
                    throw new IOException("The client closed the connection before its request ended.");
                head.Append(Encoding.ASCII.GetString(buffer, 0, read));
            }

            beforeRedirect();
            var redirect = Encoding.ASCII.GetBytes(
                "HTTP/1.1 307 Temporary Redirect\r\nLocation: /next\r\nContent-Length: 0\r\n\r\n");
            await stream.WriteAsync(redirect, 0, redirect.Length);

            try
            {
                var read = await stream.ReadAsync(buffer, 0, buffer.Length);
                return Encoding.ASCII.GetString(buffer, 0, read);
            }
            catch (IOException)
            {
                // A reset ends the connection as well.
                return string.Empty;
            }
        }

        /// <summary>
        /// Sends every request with the HTTP/1.1 serializer and answers the n-th with the n-th redirect status, then
        /// with 200.
        /// </summary>
        private sealed class Chain
        {
            private readonly int[] _redirects;
            private readonly DispatchFunc _dispatch;

            public Chain(params int[] redirects)
            {
                _redirects = redirects;
                _dispatch = new RedirectInterceptor().Wrap(DispatchAsync);
            }

            public List<UHttpRequest> Requests { get; } = new List<UHttpRequest>();

            /// <summary>The body of each dispatched request, kept because disposing a hop clears its body.</summary>
            public List<UHttpRequestBody> Bodies { get; } = new List<UHttpRequestBody>();

            /// <summary>The bytes of every request that was sent.</summary>
            public List<string> Wire { get; } = new List<string>();

            public Action<UHttpRequest> BeforeSend { get; set; }
            public Action<UHttpRequest> AfterResponse { get; set; }
            public Func<UHttpRequest, Task> AfterResponseAsync { get; set; }

            public Task SendAsync(UHttpRequest request)
            {
                return _dispatch(request, new IgnoringHandler(), new RequestContext(request), CancellationToken.None);
            }

            private async Task DispatchAsync(
                UHttpRequest request, IHttpHandler handler, RequestContext context, CancellationToken cancellationToken)
            {
                Requests.Add(request);
                var index = Requests.Count - 1;
                BeforeSend?.Invoke(request);
                Bodies.Add(request.Content);

                using (var sink = new MemoryStream())
                {
                    await Http11RequestSerializer.SerializeAsync(request, sink, cancellationToken);
                    Wire.Add(Encoding.ASCII.GetString(sink.ToArray()));
                }

                var headers = new HttpHeaders();
                var redirects = index < _redirects.Length;
                if (redirects)
                    headers.Set("Location", "/hop" + Requests.Count);
                await handler.OnResponseStartAsync(redirects ? _redirects[index] : 200, headers, null, context);
                AfterResponse?.Invoke(request);
                if (AfterResponseAsync != null)
                    await AfterResponseAsync(request);
            }
        }

        private sealed class IgnoringHandler : IHttpHandler
        {
            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(
                int statusCode, HttpHeaders headers, IResponseBodySource body, RequestContext context) => default;

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                Assert.Fail("unexpected error: " + error);
            }
        }
    }
}
