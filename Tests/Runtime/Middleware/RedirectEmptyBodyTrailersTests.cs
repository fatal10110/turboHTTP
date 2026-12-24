using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Middleware;
using TurboHTTP.Transport.Http1;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// #1819: a hop that keeps an empty body keeps its trailers, and a hop that drops a body drops its trailers
    /// together with the <c>Trailer</c> field that announces them.
    /// </summary>
    [TestFixture]
    public class RedirectEmptyBodyTrailersTests
    {
        private static readonly Uri Start = new Uri("https://a.test/start");

        public enum Body
        {
            None,
            EmptyText,
            EmptyOwnedMemory,
            UnknownLengthContent,
        }

        [Test]
        public void BodyPreservingHop_SendsTheBytesOfTheFirstHop(
            [Values(Body.None, Body.EmptyText, Body.EmptyOwnedMemory)] Body body,
            [Values(HttpMethod.POST, HttpMethod.PUT, HttpMethod.GET)] HttpMethod method)
        {
            AssertAsync.Run(async () =>
            {
                using var request = WithTrailers(Create(method, body));
                var chain = new Chain(307, 308);

                await chain.SendAsync(request);

                Assert.AreEqual(3, chain.Wire.Count);
                StringAssert.Contains("\r\nTransfer-Encoding: chunked\r\n", chain.Wire[0]);
                StringAssert.Contains("\r\nTrailer: X-Checksum\r\n", chain.Wire[0]);
                StringAssert.EndsWith("\r\n\r\n0\r\nX-Checksum: 0\r\n\r\n", chain.Wire[0]);
                Assert.AreEqual(chain.Wire[0], chain.Wire[1].Replace(" /hop1 ", " /start "));
                Assert.AreEqual(chain.Wire[0], chain.Wire[2].Replace(" /hop2 ", " /start "));
            });
        }

        [Test]
        public void HopThatDropsTheBody_SendsTheBytesOfARequestWithoutTrailers(
            [Values(Body.None, Body.EmptyOwnedMemory, Body.UnknownLengthContent)] Body body,
            [Values(301, 302, 303)] int status)
        {
            AssertAsync.Run(async () =>
            {
                using var withoutTrailers = Create(HttpMethod.POST, body);
                using var request = WithTrailers(Create(HttpMethod.POST, body));
                var expected = new Chain(status);
                var actual = new Chain(status);

                await expected.SendAsync(withoutTrailers);
                await actual.SendAsync(request);

                StringAssert.Contains("X-Checksum: 0\r\n", actual.Wire[0]);
                Assert.AreEqual(2, actual.Wire.Count);
                StringAssert.StartsWith("GET /hop1 ", actual.Wire[1]);
                StringAssert.DoesNotContain("Trailer", actual.Wire[1]);
                Assert.AreEqual(expected.Wire[1], actual.Wire[1]);
            });
        }

        [Test]
        public void HopThatDropsTheBodyAfterOneThatKeptIt_SendsNoTrailerField()
        {
            AssertAsync.Run(async () =>
            {
                using var request = WithTrailers(Create(HttpMethod.POST, Body.None));
                var chain = new Chain(307, 303);

                await chain.SendAsync(request);

                StringAssert.EndsWith("\r\n\r\n0\r\nX-Checksum: 0\r\n\r\n", chain.Wire[1]);
                StringAssert.StartsWith("GET /hop2 ", chain.Wire[2]);
                StringAssert.DoesNotContain("Trailer", chain.Wire[2]);
                StringAssert.DoesNotContain("X-Checksum", chain.Wire[2]);
            });
        }

        // The bytes main sent before #1819.
        [TestCase(307, "POST /hop1 HTTP/1.1\r\nHost: a.test\r\nUser-Agent: test\r\nContent-Length: 0\r\n")]
        [TestCase(303, "GET /hop1 HTTP/1.1\r\nHost: a.test\r\nUser-Agent: test\r\n")]
        public void EmptyBodyWithoutTrailers_SendsTheSameBytesAsBefore(int status, string head)
        {
            AssertAsync.Run(async () =>
            {
                foreach (var body in new[] { Body.None, Body.EmptyText, Body.EmptyOwnedMemory })
                {
                    using var request = Create(HttpMethod.POST, body);
                    var chain = new Chain(status);

                    await chain.SendAsync(request);

                    Assert.AreEqual(head + "Connection: keep-alive\r\n\r\n", chain.Wire[1], body.ToString());
                }
            });
        }

        // Without trailers the library did not write the field, so every hop sends it as the caller set it.
        [TestCase(307)]
        [TestCase(303)]
        public void TrailerFieldOfTheCallerWithoutTrailers_StaysOnTheHop(int status)
        {
            AssertAsync.Run(async () =>
            {
                using var request = Create(HttpMethod.POST, Body.None).WithHeader("Trailer", "X-Own");
                var chain = new Chain(status);

                await chain.SendAsync(request);

                foreach (var wire in chain.Wire)
                    StringAssert.Contains("\r\nTrailer: X-Own\r\n", wire);
            });
        }

        [Test]
        public void ReceivedEmptyBodyWithTrailers_IsReleasedByTheReceivedRequestOnly()
        {
            AssertAsync.Run(async () =>
            {
                var owner = new CountingOwner();
                using var request = WithTrailers(
                    new UHttpRequest(HttpMethod.POST, Start).WithLeasedBody(owner, 0));
                var received = request.Content;
                var chain = new Chain(307, 308);

                await chain.SendAsync(request);

                foreach (var hop in chain.Bodies)
                    Assert.AreSame(received, hop);
                chain.Requests[2].Dispose();
                Assert.AreEqual(0, owner.Disposals, "no hop owns the body");
                request.Dispose();
                Assert.AreEqual(1, owner.Disposals);
            });
        }

        [Test]
        public void EmptyBodyWithTrailersPutOnAHop_MovesToTheNextHop_AndIsReleasedAfterTheFinalOne()
        {
            AssertAsync.Run(async () =>
            {
                var owner = new CountingOwner();
                using var request = new UHttpRequest(HttpMethod.POST, Start);
                var chain = new Chain(307, 308);
                chain.BeforeSend = hop =>
                {
                    if (chain.Requests.Count == 2)
                        WithTrailers(hop.WithLeasedBody(owner, 0));
                    else if (chain.Requests.Count == 3)
                        Assert.AreEqual(0, owner.Disposals, "the final hop still sends the body");
                };

                await chain.SendAsync(request);

                Assert.IsInstanceOf<OwnedMemoryRequestBody>(chain.Bodies[1]);
                Assert.AreSame(chain.Bodies[1], chain.Bodies[2]);
                Assert.AreEqual(chain.Wire[1], chain.Wire[2].Replace(" /hop2 ", " /hop1 "));
                StringAssert.EndsWith("\r\n\r\n0\r\nX-Checksum: 0\r\n\r\n", chain.Wire[2]);
                Assert.AreEqual(1, owner.Disposals);
            });
        }

        private static UHttpRequest Create(HttpMethod method, Body body)
        {
            var request = new UHttpRequest(method, Start).WithHeader("User-Agent", "test");
            switch (body)
            {
                case Body.EmptyText:
                    return request.WithBody(string.Empty);
                case Body.EmptyOwnedMemory:
                    return request.WithLeasedBody(new CountingOwner(), 0);
                case Body.UnknownLengthContent:
                    // HTTP/1.1 sends trailers only after a chunked body, so this one has no known length.
                    return request.WithStreamBody(new MemoryStream(new byte[] { (byte)'a' }));
                default:
                    return request;
            }
        }

        private static UHttpRequest WithTrailers(UHttpRequest request)
        {
            return request.WithRequestTrailers(new[] { "X-Checksum" }, () =>
            {
                var trailers = new HttpHeaders();
                trailers.Set("X-Checksum", "0");
                return trailers;
            });
        }

        private sealed class CountingOwner : IMemoryOwner<byte>
        {
            public int Disposals { get; private set; }

            public Memory<byte> Memory { get; } = new byte[1];

            public void Dispose() => Disposals++;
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

            /// <summary>The bytes of every request.</summary>
            public List<string> Wire { get; } = new List<string>();

            public Action<UHttpRequest> BeforeSend { get; set; }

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
