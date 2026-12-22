using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Auth;
using TurboHTTP.Core;
using TurboHTTP.Middleware;
using TurboHTTP.Retry;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// Regression tests for #785: a send through the four rewriting first-party interceptors makes one request
    /// copy, which the later ones change in place. A request that the caller, a third-party interceptor, a retry
    /// or a redirect still holds is never changed in place.
    /// </summary>
    [TestFixture]
    public class InterceptorSingleCopyTests
    {
        private static readonly Uri Target = new Uri("https://a.test/start");

        private static readonly string[] Orders =
        {
            "Defaults,Cookie,Auth,Decompression",
            "Decompression,Auth,Cookie,Defaults",
            "Auth,Defaults,Decompression,Cookie",
            "Cookie,Decompression,Defaults,Auth"
        };

#if NETCOREAPP
        // Large enough that one request copy outweighs everything else a send allocates, so
        // "bytes per send / bytes per copy" is the number of copies.
        private const int MetadataEntries = 500;

        [TestCaseSource(nameof(Orders))]
        public void FourInterceptors_MakeOneCopyPerSend(string order)
        {
            Assert.AreEqual(1, CopiesPerSend(MetadataEntries, Chain(order)));
        }

        [Test]
        public void InterceptorsThatChangeNothing_PassTheCopyOn()
        {
            // The first copies; the empty jar and the second defaults (same name) change nothing.
            Assert.AreEqual(1, CopiesPerSend(
                MetadataEntries,
                Defaults(),
                new CookieInterceptor(new CookieJar()),
                Defaults(),
                new DecompressionInterceptor(automaticDecompression: false),
                new AuthInterceptor(new StaticTokenProvider(string.Empty)),
                Create("Auth"),
                new AuthInterceptor(new StaticTokenProvider("unused")),
                new DecompressionInterceptor()));
        }

        [Test]
        public void ThirdPartyInterceptorsBetween_KeepOneCopyEach()
        {
            Assert.AreEqual(4, CopiesPerSend(MetadataEntries, Separate(Chain(Orders[0]))));
        }

        // RetryOnUnauthorized needs the request as it was received for the second attempt, so Auth always copies.
        [TestCase(true, 1)]
        [TestCase(false, 2)]
        public void UnauthorizedRetryEnabled_AuthMakesItsOwnCopy(bool authOutermost, int copies)
        {
            var auth = new AuthInterceptor(
                new RotatingTokenProvider(), new AuthInterceptorOptions { RetryOnUnauthorized = true });
            var chain = Chain("Defaults,Cookie,Decompression").ToList();
            chain.Insert(authOutermost ? 0 : 1, auth);

            Assert.AreEqual(copies, CopiesPerSend(MetadataEntries, chain.ToArray()));
        }

        /// <summary>The numbers of the PR: a plain GET, with the copies of the old chain and with one.</summary>
        [Test]
        public void PlainGet_AllocatesLessThanWithACopyPerInterceptor()
        {
            var single = BytesPerSend(0, Chain(Orders[0]));
            var separated = BytesPerSend(0, Separate(Chain(Orders[0])));
            var passThroughs = BytesPerSend(0, Separate(Array.Empty<IHttpInterceptor>(), 4));
            var copy = BytesPerCopy(0);
            TestContext.WriteLine(
                $"four interceptors: {single} B per send; one copy each: {separated} B; copy: {copy} B; pass-throughs: {passThroughs} B");

            Assert.LessOrEqual(single + 3 * copy, separated);
        }

        private static long CopiesPerSend(int metadataEntries, params IHttpInterceptor[] interceptors)
        {
            return BytesPerSend(metadataEntries, interceptors) / BytesPerCopy(metadataEntries);
        }

        private static long BytesPerCopy(int metadataEntries)
        {
            using var request = CreateRequest(metadataEntries);
            return ThreadAllocations.PerRun(() => request.CreateDerived());
        }

        private static long BytesPerSend(int metadataEntries, params IHttpInterceptor[] interceptors)
        {
            var pipeline = new InterceptorPipeline(interceptors, new SilentTransport()).Pipeline;
            using var request = CreateRequest(metadataEntries);
            var handler = new SilentHandler();
            return ThreadAllocations.PerRun(() =>
            {
                var send = pipeline(request, handler, new RequestContext(request), CancellationToken.None);
                if (send.Status != TaskStatus.RanToCompletion)
                    throw new InvalidOperationException("the send must complete synchronously to be measured");
            });
        }

        private static UHttpRequest CreateRequest(int metadataEntries)
        {
            var request = new UHttpRequest(HttpMethod.GET, Target);
            for (int i = 0; i < metadataEntries; i++)
                request.WithMetadata("key-" + i, null);
            return request;
        }

        private sealed class SilentTransport : IHttpTransport
        {
            public Task DispatchAsync(UHttpRequest request, IHttpHandler handler, RequestContext context, CancellationToken cancellationToken = default)
            {
                return Task.CompletedTask;
            }

            public void Dispose()
            {
            }
        }

        private sealed class SilentHandler : IHttpHandler
        {
            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(int statusCode, HttpHeaders headers, IResponseBodySource body, RequestContext context)
            {
                return default;
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
            }
        }
#endif

        [TestCaseSource(nameof(Orders))]
        public void WireHeaders_AreTheSameAsWithACopyPerInterceptor(string order)
        {
            AssertAsync.Run(async () =>
            {
                var inPlace = await SendAsync(_ => Ok(), Chain(order));
                var copied = await SendAsync(_ => Ok(), Separate(Chain(order)));

                Assert.AreEqual(
                    "Accept-Encoding: gzip, deflate|Authorization: Bearer token-1|Cookie: session=1|X-Default: 1|X-Caller: c",
                    inPlace.Single().Headers);
                Assert.AreEqual(copied.Single().Headers, inPlace.Single().Headers);
            });
        }

        [Test]
        public void ThirdPartyInterceptor_KeepsTheRequestItReceivedUnchanged_AndCanSendItAgain()
        {
            AssertAsync.Run(async () =>
            {
                var jar = Jar();
                var keeper = new KeepingInterceptor(sends: 2);
                var sent = await SendAsync(
                    index => index == 0 ? Respond(200, "Set-Cookie", "session=2; Path=/") : Ok(),
                    Defaults(), keeper, new CookieInterceptor(jar), Create("Auth"), Create("Decompression"));

                Assert.AreEqual(2, sent.Count);
                Assert.AreEqual("session=1", sent[0].Cookie);
                Assert.AreEqual("session=2", sent[1].Cookie, "the second send must not carry the first one's cookies");
                Assert.AreNotSame(sent[0].Request, sent[1].Request);
                CollectionAssert.DoesNotContain(sent.Select(s => s.Request), keeper.Kept);
                Assert.AreEqual("X-Default: 1|X-Caller: c", keeper.HeadersOnReceipt);
                Assert.AreEqual(keeper.HeadersOnReceipt, Describe(keeper.Kept));
            });
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Retry_SendsEveryAttemptFromTheRequestItReceived(bool retryOutermost)
        {
            AssertAsync.Run(async () =>
            {
                var retry = new RetryInterceptor(new RetryPolicy { MaxRetries = 1, InitialDelay = TimeSpan.Zero, UseJitter = false });
                var cookie = new CookieInterceptor(Jar());
                var chain = retryOutermost
                    ? new IHttpInterceptor[] { retry, Defaults(), cookie, Create("Auth"), Create("Decompression") }
                    : new IHttpInterceptor[] { Defaults(), retry, cookie, Create("Auth"), Create("Decompression") };

                var sent = await SendAsync(
                    index => index == 0 ? Respond(503, "Set-Cookie", "session=2; Path=/") : Ok(), chain);

                Assert.AreEqual(2, sent.Count);
                Assert.AreNotSame(sent[0].Request, sent[1].Request);
                Assert.AreEqual("session=1", sent[0].Cookie);
                Assert.AreEqual("session=2", sent[1].Cookie);
                Assert.AreEqual("Bearer token-1", sent[1].Authorization);
            });
        }

        [Test]
        public void UnauthorizedRetry_OfAHandedOverRequest_CarriesNothingOfTheFirstAttempt()
        {
            AssertAsync.Run(async () =>
            {
                var auth = new AuthInterceptor(
                    new RotatingTokenProvider(), new AuthInterceptorOptions { RetryOnUnauthorized = true });
                var sent = await SendAsync(
                    index => index == 0 ? Respond(401, "Set-Cookie", "session=2; Path=/") : Ok(),
                    Defaults(), auth, new CookieInterceptor(Jar()), Create("Decompression"));

                Assert.AreEqual(2, sent.Count);
                Assert.AreNotSame(sent[0].Request, sent[1].Request);
                Assert.AreEqual("Bearer token-1", sent[0].Authorization);
                Assert.AreEqual("Bearer token-2", sent[1].Authorization);
                Assert.AreEqual("session=1", sent[0].Cookie);
                Assert.AreEqual("session=2", sent[1].Cookie);
                Assert.AreEqual("Bearer token-1", sent[0].Request.Headers.Get("Authorization"),
                    "the first attempt's request is not rewritten for the second");
            });
        }

        [TestCase(0)]
        [TestCase(2)]
        [TestCase(4)]
        public void CrossOriginRedirect_LeavesCredentialsOnTheirHop(int redirectIndex)
        {
            AssertAsync.Run(async () =>
            {
                var chain = new List<IHttpInterceptor>
                {
                    Create("Auth"), new CookieInterceptor(Jar()), Defaults(), Create("Decompression")
                };
                chain.Insert(redirectIndex, new RedirectInterceptor());

                // a.test -> b.test -> a.test
                var sent = await SendAsync(
                    index => index == 0 ? Respond(302, "Location", "https://b.test/other")
                        : index == 1 ? Respond(302, "Location", "https://a.test/back")
                        : Ok(),
                    chain.ToArray());

                CollectionAssert.AreEqual(
                    new[] { "https://a.test/start", "https://b.test/other", "https://a.test/back" },
                    sent.Select(s => s.Request.Uri.AbsoluteUri));
                CollectionAssert.AreEqual(
                    new[] { "Bearer token-1", null, "Bearer token-1" }, sent.Select(s => s.Authorization));
                CollectionAssert.AreEqual(
                    new[] { "session=1", null, "session=1" }, sent.Select(s => s.Cookie));
                foreach (var hop in sent)
                {
                    Assert.AreEqual(hop.Headers, Describe(hop.Request), "a sent request must not change afterwards");
                    StringAssert.Contains("X-Default: 1", hop.Headers);
                }
            });
        }

        [Test]
        public void FailedSend_DisposesTheCopy_AndRestoresTheCallersRequest()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new FailingTransport();
                using var request = new UHttpRequest(HttpMethod.GET, Target);
                var context = new RequestContext(request);

                Exception thrown = null;
                try
                {
                    await new TestInterceptorPipeline(Chain(Orders[0]), transport).ExecuteAsync(request, context);
                }
                catch (Exception ex)
                {
                    thrown = ex;
                }

                Assert.IsNotNull(thrown);
                Assert.AreNotSame(request, transport.Request);
                Assert.Throws<ObjectDisposedException>(() => transport.Request.ThrowIfDisposed());
                Assert.DoesNotThrow(() => request.ThrowIfDisposed());
                Assert.AreSame(request, context.Request);
                Assert.AreEqual(0, request.Headers.Count);
            });
        }

        [Test]
        public void ClientSend_LeavesTheCallersRequestUnchanged()
        {
            AssertAsync.Run(async () =>
            {
                UHttpRequest dispatched = null;
                var transport = new MockTransport((request, context, ct) =>
                {
                    dispatched = request;
                    return Task.FromResult(Ok()(request, context));
                });
                using var client = new UHttpClient(new UHttpClientOptions
                {
                    Transport = transport,
                    DisposeTransport = true,
                    Interceptors = Chain(Orders[0]).ToList()
                });
                var request = client.Get(Target.AbsoluteUri).WithHeader("X-Caller", "c");

                using var response = await request.SendBufferedAsync();

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreNotSame(request, dispatched);
                Assert.AreEqual("Bearer token-1", dispatched.Headers.Get("Authorization"));
                Assert.AreEqual("X-Caller: c", Describe(request));
            });
        }

        // Sends a request with an X-Caller header, checks that it is unchanged, and returns what the transport got.
        private static async Task<List<Sent>> SendAsync(
            Func<int, Func<UHttpRequest, RequestContext, UHttpResponse>> respond,
            params IHttpInterceptor[] chain)
        {
            var sent = new List<Sent>();
            var transport = new MockTransport((req, ctx, ct) =>
            {
                Assert.AreSame(req, ctx.Request);
                sent.Add(new Sent(req));
                return Task.FromResult(respond(sent.Count - 1)(req, ctx));
            });
            using var request = new UHttpRequest(HttpMethod.GET, Target).WithHeader("X-Caller", "c");
            var context = new RequestContext(request);

            using var response = await new TestInterceptorPipeline(chain, transport).ExecuteAsync(request, context);

            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("X-Caller: c", Describe(request), "the caller's request must not change");
            Assert.AreSame(request, context.Request);
            return sent;
        }

        private static Func<UHttpRequest, RequestContext, UHttpResponse> Ok() => Respond(200, "X-Ok", "1");

        private static Func<UHttpRequest, RequestContext, UHttpResponse> Respond(int status, string name, string value)
        {
            return (request, context) =>
            {
                var headers = new HttpHeaders();
                headers.Set(name, value);
                return new UHttpResponse((HttpStatusCode)status, headers, Array.Empty<byte>(), context.Elapsed, request);
            };
        }

        private static IHttpInterceptor[] Chain(string order) => order.Split(',').Select(Create).ToArray();

        // A third-party interceptor before and after every given one.
        private static IHttpInterceptor[] Separate(IHttpInterceptor[] chain, int extra = 0)
        {
            var separated = new List<IHttpInterceptor> { new PassThroughInterceptor() };
            foreach (var interceptor in chain)
            {
                separated.Add(interceptor);
                separated.Add(new PassThroughInterceptor());
            }

            for (int i = 0; i < extra; i++)
                separated.Add(new PassThroughInterceptor());
            return separated.ToArray();
        }

        private static IHttpInterceptor Create(string name)
        {
            switch (name)
            {
                case "Defaults":
                    return Defaults();
                case "Cookie":
                    return new CookieInterceptor(Jar());
                case "Auth":
                    return new AuthInterceptor(new StaticTokenProvider("token-1"));
                case "Decompression":
                    return new DecompressionInterceptor();
                default:
                    throw new ArgumentOutOfRangeException(nameof(name), name, null);
            }
        }

        private static DefaultHeadersInterceptor Defaults()
        {
            var headers = new HttpHeaders();
            headers.Set("X-Default", "1");
            return new DefaultHeadersInterceptor(headers);
        }

        private static CookieJar Jar()
        {
            var jar = new CookieJar();
            jar.StoreFromSetCookieHeaders(Target, new[] { "session=1; Path=/" });
            return jar;
        }

        private static string Describe(UHttpRequest request)
        {
            return string.Join("|", request.Headers
                .Select(header => header.Key + ": " + header.Value)
                .OrderBy(line => line.StartsWith("X-Caller", StringComparison.Ordinal) ? 1 : 0)
                .ThenBy(line => line, StringComparer.Ordinal));
        }

        private sealed class Sent
        {
            public readonly UHttpRequest Request;
            public readonly string Headers;
            public readonly string Authorization;
            public readonly string Cookie;

            public Sent(UHttpRequest request)
            {
                Request = request;
                Headers = Describe(request);
                Authorization = request.Headers.Get("Authorization");
                Cookie = request.Headers.Get("Cookie");
            }
        }

        private sealed class FailingTransport : IHttpTransport
        {
            public UHttpRequest Request { get; private set; }

            public async Task DispatchAsync(UHttpRequest request, IHttpHandler handler, RequestContext context, CancellationToken cancellationToken = default)
            {
                Request = request;
                await Task.Yield();
                throw new InvalidOperationException("transport failed");
            }

            public void Dispose()
            {
            }
        }

        private sealed class PassThroughInterceptor : IHttpInterceptor
        {
            public DispatchFunc Wrap(DispatchFunc next)
            {
                return (request, handler, context, cancellationToken) => next(request, handler, context, cancellationToken);
            }
        }

        /// <summary>A third-party interceptor that keeps the request it received and sends it several times.</summary>
        private sealed class KeepingInterceptor : IHttpInterceptor
        {
            private readonly int _sends;

            public KeepingInterceptor(int sends)
            {
                _sends = sends;
            }

            public UHttpRequest Kept { get; private set; }
            public string HeadersOnReceipt { get; private set; }

            public DispatchFunc Wrap(DispatchFunc next)
            {
                return async (request, handler, context, cancellationToken) =>
                {
                    Kept = request;
                    HeadersOnReceipt = Describe(request);
                    for (int i = 1; i < _sends; i++)
                        await next(request, new DiscardingHandler(), context, cancellationToken);
                    await next(request, handler, context, cancellationToken);
                };
            }
        }

        private sealed class DiscardingHandler : IHttpHandler
        {
            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(int statusCode, HttpHeaders headers, IResponseBodySource body, RequestContext context)
            {
                return body?.DisposeAsync() ?? default;
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
            }
        }

        private sealed class RotatingTokenProvider : IAuthTokenProvider, IAuthTokenInvalidator
        {
            public Task<string> GetTokenAsync(CancellationToken cancellationToken = default)
            {
                return Task.FromResult("token-1");
            }

            public Task<string> InvalidateTokenAsync(string rejectedToken, CancellationToken cancellationToken = default)
            {
                return Task.FromResult("token-2");
            }
        }
    }
}
