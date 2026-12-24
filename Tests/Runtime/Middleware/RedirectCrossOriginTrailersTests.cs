using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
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
    /// #1863: a hop to another origin sends no trailer whose name it also removes from the header fields, and does
    /// not list one in <c>Trailer</c>. The trailers stay as they are on the body the hops share.
    /// </summary>
    [TestFixture]
    public class RedirectCrossOriginTrailersTests
    {
        private const string A = "https://a.test";
        private const string B = "https://b.test";

        private const string AllAnnounced = "\r\nTrailer: X-Checksum, cookie, X-Key, X-Last\r\n";
        private const string AllSent =
            "\r\n0\r\nX-Checksum: 1\r\nCookie: sid=secret\r\nx-key: secret\r\nX-Undeclared: secret\r\nX-Last: 2\r\n\r\n";
        private const string OthersAnnounced = "\r\nTrailer: X-Checksum, X-Last\r\n";
        private const string OthersSent = "\r\n0\r\nX-Checksum: 1\r\nX-Last: 2\r\n\r\n";

        private static readonly string[] Stripped = { "x-KEY", "x-undeclared" };

        [TestCase(307, HttpMethod.POST)]
        [TestCase(308, HttpMethod.POST)]
        [TestCase(301, HttpMethod.PUT)]
        [TestCase(302, HttpMethod.PUT)]
        public void CrossOriginHop_SendsTheOtherTrailersOnly(int status, HttpMethod method)
        {
            AssertAsync.Run(async () =>
            {
                using var request = WithTrailers(Create(method));
                var chain = new Chain(Stripped, (status, B + "/x"));

                await chain.SendAsync(request);

                AssertAll(chain.Wire[0]);
                AssertOthersOnly(chain.Wire[1]);
            });
        }

        [Test]
        public void CrossOriginHop_WithoutAList_LeavesOutCookieOnly()
        {
            AssertAsync.Run(async () =>
            {
                using var request = WithTrailers(Create(HttpMethod.POST));
                var chain = new Chain(null, (307, B + "/x"));

                await chain.SendAsync(request);

                StringAssert.Contains("\r\nTrailer: X-Checksum, X-Key, X-Last\r\n", chain.Wire[1]);
                Assert.AreEqual(AllSent.Replace("Cookie: sid=secret\r\n", string.Empty), TailOf(chain.Wire[1]));
            });
        }

        [Test]
        public void CrossOriginHop_LeavesOutTheNamesTheRequestLists()
        {
            AssertAsync.Run(async () =>
            {
                using var request = WithTrailers(Create(HttpMethod.POST))
                    .WithMetadata(RequestMetadataKeys.CrossOriginStrippedHeaders, Stripped);
                var chain = new Chain(null, (307, B + "/x"));

                await chain.SendAsync(request);

                AssertOthersOnly(chain.Wire[1]);
            });
        }

        [Test]
        public void SameOriginHop_SendsTheBytesOfTheFirstHop()
        {
            AssertAsync.Run(async () =>
            {
                using var request = WithTrailers(Create(HttpMethod.POST));
                var chain = new Chain(Stripped, (307, A + "/x"));

                await chain.SendAsync(request);

                AssertAll(chain.Wire[0]);
                Assert.AreEqual(chain.Wire[0], chain.Wire[1].Replace(" /x ", " /start "));
            });
        }

        // The header fields a hop removed do not come back on a later hop, and neither do the trailers.
        [TestCase(B + "/y")]
        [TestCase(A + "/y")]
        public void HopAfterACrossOriginHop_StillLeavesThemOut(string next)
        {
            AssertAsync.Run(async () =>
            {
                using var request = WithTrailers(Create(HttpMethod.POST));
                var chain = new Chain(Stripped, (307, B + "/x"), (307, next));

                await chain.SendAsync(request);

                AssertOthersOnly(chain.Wire[1]);
                AssertOthersOnly(chain.Wire[2]);
            });
        }

        [Test]
        public void CrossOriginHop_WithNoTrailerLeft_AnnouncesNoneAndKeepsTheFraming()
        {
            AssertAsync.Run(async () =>
            {
                using var request = Create(HttpMethod.POST).WithRequestTrailers(
                    new[] { "Cookie" }, () => Fields(("Cookie", "sid=secret")));
                var chain = new Chain(null, (307, B + "/x"));

                await chain.SendAsync(request);

                StringAssert.Contains("\r\nTransfer-Encoding: chunked\r\n", chain.Wire[1]);
                StringAssert.DoesNotContain("Trailer", chain.Wire[1]);
                Assert.AreEqual("\r\n0\r\n\r\n", TailOf(chain.Wire[1]));
                Assert.IsFalse(chain.TrailerFields[1]);
            });
        }

        [Test]
        public void SharedBody_KeepsItsTrailers()
        {
            AssertAsync.Run(async () =>
            {
                using var request = WithTrailers(Create(HttpMethod.POST));
                var body = request.Content;
                var provider = body.TrailerProvider;
                var chain = new Chain(Stripped, (307, B + "/x"));

                await chain.SendAsync(request);

                Assert.AreSame(body, chain.Bodies[1]);
                Assert.AreSame(provider, body.TrailerProvider);
                CollectionAssert.AreEqual(new[] { "X-Checksum", "cookie", "X-Key", "X-Last" }, body.DeclaredTrailerNames);
                AssertAll(await SerializeAsync(request));
            });
        }

        [Test]
        public void EveryCopyOfTheHop_LeavesThemOut()
        {
            AssertAsync.Run(async () =>
            {
                // A stream body cannot be cloned.
                using var request = WithTrailers(
                    Create(HttpMethod.POST).WithBodyFactory(_ => new ValueTask<Stream>(Content())));
                using var hop = CrossOriginHop(request);

                using var derived = hop.CreateDerived();
                using var derivedAgain = derived.CreateDerived(TimeSpan.FromSeconds(1));
                using var clone = hop.Clone();
                using var clientCopy = hop.CreateClientPolicyCopy(TimeSpan.FromSeconds(1), null);
                using var resynced = hop.CreateDerived().WithHeader("Trailer", "Cookie");

                foreach (var copy in new[] { derived, derivedAgain, clone, clientCopy, resynced })
                {
                    Assert.AreEqual("X-Checksum, X-Last", copy.Headers.GetCombined("Trailer"));
                    AssertOthersOnly(await SerializeAsync(copy));
                }
            });
        }

        // Like a header an inner interceptor sets on the hop.
        [Test]
        public void TrailersSetOnTheHopItself_AreSent()
        {
            AssertAsync.Run(async () =>
            {
                using var request = WithTrailers(Create(HttpMethod.POST));
                using var hop = CrossOriginHop(request);
                using var own = WithTrailers(hop.CreateDerived().WithStreamBody(Content()));

                AssertAll(await SerializeAsync(own));
                AssertOthersOnly(await SerializeAsync(hop));
            });
        }

        // The Expect: 100-continue exchange writes the head and the body in two calls.
        [Test]
        public void CrossOriginHop_HeadAndBodyWrittenApart_LeavesThemOut()
        {
            AssertAsync.Run(async () =>
            {
                using var request = WithTrailers(Create(HttpMethod.POST));
                using var hop = CrossOriginHop(request);
                using var sink = new MemoryStream();

                await Http11RequestSerializer.SerializeHeadersAsync(hop, sink, CancellationToken.None);
                using (var session = await hop.Content.OpenReadSessionAsync(CancellationToken.None))
                {
                    await Http11RequestSerializer.SerializeBodyAsync(
                        sink, hop.Content, session, CancellationToken.None, withheldTrailerNames: hop.WithheldTrailerNames);
                }

                AssertOthersOnly(Encoding.ASCII.GetString(sink.ToArray()));
            });
        }

        // Without trailers the field is the caller's own.
        [TestCase(307, "X-Own, cookie, X-KEY", "X-Own")]
        [TestCase(303, "X-Own, cookie, X-KEY", "X-Own")]
        [TestCase(307, "Cookie", null)]
        [TestCase(307, "X-Own,X-Other", "X-Own,X-Other")]
        public void TrailerFieldOfTheCaller_CrossOriginHop_ListsTheOtherNames(int status, string value, string expected)
        {
            AssertAsync.Run(async () =>
            {
                using var request = Create(HttpMethod.POST).WithHeader("Trailer", value);
                var chain = new Chain(Stripped, (status, B + "/x"));

                await chain.SendAsync(request);

                StringAssert.Contains("\r\nTrailer: " + value + "\r\n", chain.Wire[0]);
                if (expected == null)
                    StringAssert.DoesNotContain("Trailer", chain.Wire[1]);
                else
                    StringAssert.Contains("\r\nTrailer: " + expected + "\r\n", chain.Wire[1]);
            });
        }

        [Test]
        public void TrailerFieldOfTheCaller_InTwoLines_IsReadAsOneList()
        {
            using var request = Create(HttpMethod.POST);
            request.Headers.Add("Trailer", "Cookie");
            request.Headers.Add("Trailer", "X-Own, Authorization, X-Other");

            using var hop = CrossOriginHop(request);

            CollectionAssert.AreEqual(new[] { "X-Own, X-Other" }, hop.Headers.GetValues("Trailer"));
        }

        [Test]
        public void TrailerFieldOfTheCaller_SameOriginHop_StaysAsItIs()
        {
            AssertAsync.Run(async () =>
            {
                using var request = Create(HttpMethod.POST).WithHeader("Trailer", "X-Own, Cookie");
                var chain = new Chain(Stripped, (307, A + "/x"));

                await chain.SendAsync(request);

                StringAssert.Contains("\r\nTrailer: X-Own, Cookie\r\n", chain.Wire[1]);
            });
        }

#if NETCOREAPP
        [Test]
        public void CrossOriginHop_WithoutTrailers_AllocatesNoMoreThanASameOriginHop()
        {
            using var request = Create(HttpMethod.POST);
            var target = new Uri(B + "/x");

            var sameOrigin = ThreadAllocations.PerRun(() => GC.KeepAlive(RedirectInterceptor.BuildRedirectRequest(
                request, target, HttpStatusCode.TemporaryRedirect, crossOrigin: false, Stripped)));
            var crossOrigin = ThreadAllocations.PerRun(() => GC.KeepAlive(RedirectInterceptor.BuildRedirectRequest(
                request, target, HttpStatusCode.TemporaryRedirect, crossOrigin: true, Stripped)));

            Assert.AreEqual(sameOrigin, crossOrigin);
        }
#endif

        private static void AssertAll(string wire)
        {
            StringAssert.Contains(AllAnnounced, wire);
            Assert.AreEqual(AllSent, TailOf(wire));
        }

        private static void AssertOthersOnly(string wire)
        {
            StringAssert.Contains("\r\nTransfer-Encoding: chunked\r\n", wire);
            StringAssert.Contains(OthersAnnounced, wire);
            Assert.AreEqual(OthersSent, TailOf(wire));
            StringAssert.DoesNotContain("secret", wire);
        }

        /// <summary>What follows the only body chunk: the CRLF of the chunk, the last chunk and the trailer section.</summary>
        private static string TailOf(string wire)
        {
            const string Chunk = "\r\n\r\n3\r\nabc";
            var start = wire.IndexOf(Chunk, StringComparison.Ordinal);
            Assert.GreaterOrEqual(start, 0, wire);
            return wire.Substring(start + Chunk.Length);
        }

        private static UHttpRequest CrossOriginHop(UHttpRequest request)
        {
            return RedirectInterceptor.BuildRedirectRequest(
                request, new Uri(B + "/x"), HttpStatusCode.TemporaryRedirect, crossOrigin: true, Stripped);
        }

        // HTTP/1.1 sends trailers only after a chunked body, so this one has no known length.
        private static UHttpRequest Create(HttpMethod method)
        {
            return new UHttpRequest(method, new Uri(A + "/start"))
                .WithHeader("User-Agent", "test")
                .WithStreamBody(Content());
        }

        private static Stream Content() => new MemoryStream(Encoding.ASCII.GetBytes("abc"));

        private static UHttpRequest WithTrailers(UHttpRequest request)
        {
            return request.WithRequestTrailers(
                new[] { "X-Checksum", "cookie", "X-Key", "X-Last" },
                () => Fields(
                    ("X-Checksum", "1"),
                    ("Cookie", "sid=secret"),
                    ("x-key", "secret"),
                    ("X-Undeclared", "secret"),
                    ("X-Last", "2")));
        }

        private static HttpHeaders Fields(params (string Name, string Value)[] fields)
        {
            var headers = new HttpHeaders();
            foreach (var (name, value) in fields)
                headers.Set(name, value);
            return headers;
        }

        private static async Task<string> SerializeAsync(UHttpRequest request)
        {
            using var sink = new MemoryStream();
            await Http11RequestSerializer.SerializeAsync(request, sink, CancellationToken.None);
            return Encoding.ASCII.GetString(sink.ToArray());
        }

        /// <summary>
        /// Sends every request with the HTTP/1.1 serializer and answers the n-th with the n-th redirect, then with 200.
        /// </summary>
        private sealed class Chain
        {
            private readonly (int Status, string Location)[] _redirects;
            private readonly DispatchFunc _dispatch;

            public Chain(string[] stripped, params (int Status, string Location)[] redirects)
            {
                _redirects = redirects;
                var interceptor = stripped != null ? new RedirectInterceptor(stripped) : new RedirectInterceptor();
                _dispatch = interceptor.Wrap(DispatchAsync);
            }

            public List<UHttpRequestBody> Bodies { get; } = new List<UHttpRequestBody>();

            /// <summary>Whether each request had a <c>Trailer</c> field.</summary>
            public List<bool> TrailerFields { get; } = new List<bool>();

            /// <summary>The bytes of every request.</summary>
            public List<string> Wire { get; } = new List<string>();

            public Task SendAsync(UHttpRequest request)
            {
                return _dispatch(request, new IgnoringHandler(), new RequestContext(request), CancellationToken.None);
            }

            private async Task DispatchAsync(
                UHttpRequest request, IHttpHandler handler, RequestContext context, CancellationToken cancellationToken)
            {
                var index = Wire.Count;
                Bodies.Add(request.Content);
                TrailerFields.Add(request.Headers.Contains("Trailer"));
                Wire.Add(await SerializeAsync(request));

                var headers = new HttpHeaders();
                var redirects = index < _redirects.Length;
                if (redirects)
                    headers.Set("Location", _redirects[index].Location);
                await handler.OnResponseStartAsync(redirects ? _redirects[index].Status : 200, headers, null, context);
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
