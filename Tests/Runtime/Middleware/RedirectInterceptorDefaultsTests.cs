using System;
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
    /// Regression tests for #806: the <see cref="RedirectInterceptor"/> constructor defaults apply to
    /// requests created by a <see cref="UHttpClient"/> whose redirect options were left unset; an
    /// explicitly assigned option and per-request metadata still override them.
    /// </summary>
    [TestFixture]
    public class RedirectInterceptorDefaultsTests
    {
        private const string StartUrl = "https://example.test/loop";

        private sealed class LoopTransport
        {
            private int _hops;

            public int Hops => Volatile.Read(ref _hops);

            public MockTransport Create()
            {
                return new MockTransport((req, ctx, ct) =>
                {
                    // A distinct target per hop, so the hop limit trips before redirect-loop detection.
                    var hop = Interlocked.Increment(ref _hops);
                    var headers = new HttpHeaders();
                    headers.Set("Location", "/hop/" + hop);
                    return Task.FromResult(new UHttpResponse(
                        HttpStatusCode.Found, headers, Array.Empty<byte>(), ctx.Elapsed, req));
                });
            }
        }

        private static UHttpClient CreateClient(MockTransport transport, RedirectInterceptor interceptor, Action<UHttpClientOptions> configure = null)
        {
            var options = new UHttpClientOptions
            {
                Transport = transport,
                Interceptors = { interceptor }
            };
            configure?.Invoke(options);
            return new UHttpClient(options);
        }

        private static void AssertLimit(Func<UHttpRequest> createRequest, LoopTransport loop, int expectedLimit)
        {
            var ex = AssertAsync.ThrowsAsync<UHttpException>(async () =>
            {
                using (await createRequest().SendBufferedAsync())
                {
                }
            });

            Assert.AreEqual(UHttpErrorType.InvalidRequest, ex.HttpError.Type);
            StringAssert.Contains("Redirect limit exceeded (" + expectedLimit + ")", ex.Message);
            Assert.AreEqual(expectedLimit + 1, loop.Hops, "the original request plus one dispatch per followed redirect");
        }

        [Test]
        public void CtorMaxRedirects_LimitsClientCreatedRequest_WhenOptionUnset()
        {
            var loop = new LoopTransport();
            using var client = CreateClient(loop.Create(), new RedirectInterceptor(defaultMaxRedirects: 2));

            AssertLimit(() => client.Get(StartUrl), loop, 2);
        }

        [Test]
        public void CtorFollowRedirectsFalse_ReturnsRedirectToCaller_WhenOptionUnset()
        {
            AssertAsync.Run(async () =>
            {
                var loop = new LoopTransport();
                using var client = CreateClient(loop.Create(), new RedirectInterceptor(defaultFollowRedirects: false));

                using (var response = await client.Get(StartUrl).SendBufferedAsync())
                {
                    Assert.AreEqual(HttpStatusCode.Found, response.StatusCode);
                }

                Assert.AreEqual(1, loop.Hops, "the redirect must not be followed");
            });
        }

        [Test]
        public void ExplicitOptionMaxRedirects_WinsOverCtorDefault()
        {
            var loop = new LoopTransport();
            using var client = CreateClient(
                loop.Create(), new RedirectInterceptor(defaultMaxRedirects: 5), o => o.MaxRedirects = 1);

            AssertLimit(() => client.Get(StartUrl), loop, 1);
        }

        [Test]
        public void ExplicitOptionEqualToBuiltInDefault_StillWinsOverCtorDefault()
        {
            // "Explicit" means assigned, not "different from 10": an app that writes MaxRedirects = 10
            // gets 10 even with an interceptor constructed with 2.
            var loop = new LoopTransport();
            using var client = CreateClient(
                loop.Create(), new RedirectInterceptor(defaultMaxRedirects: 2), o => o.MaxRedirects = 10);

            AssertLimit(() => client.Get(StartUrl), loop, 10);
        }

        [Test]
        public void ExplicitOptionFollowRedirectsTrue_WinsOverCtorFalse()
        {
            var loop = new LoopTransport();
            using var client = CreateClient(
                loop.Create(),
                new RedirectInterceptor(defaultFollowRedirects: false, defaultMaxRedirects: 1),
                o => o.FollowRedirects = true);

            AssertLimit(() => client.Get(StartUrl), loop, 1);
        }

        [Test]
        public void PerRequestMetadata_WinsOverOptionAndCtorDefault()
        {
            var loop = new LoopTransport();
            using var client = CreateClient(
                loop.Create(), new RedirectInterceptor(defaultMaxRedirects: 5), o => o.MaxRedirects = 1);

            AssertLimit(() => client.Get(StartUrl).WithMetadata(RequestMetadataKeys.MaxRedirects, 3), loop, 3);
        }

        [Test]
        public void UnsetOptions_ReportBuiltInDefaults_AndWriteNoRedirectMetadata()
        {
            var options = new UHttpClientOptions();
            Assert.IsTrue(options.FollowRedirects);
            Assert.AreEqual(10, options.MaxRedirects);

            options.Transport = new MockTransport();
            options.Interceptors.Add(new RedirectInterceptor());
            using var client = new UHttpClient(options.Clone());
            using var request = client.Get(StartUrl);

            Assert.IsFalse(request.Metadata.ContainsKey(RequestMetadataKeys.FollowRedirects), "an unset option stays unset through Clone");
            Assert.IsFalse(request.Metadata.ContainsKey(RequestMetadataKeys.MaxRedirects), "an unset option stays unset through Clone");
        }

        [Test]
        public void Clone_PreservesExplicitRedirectOptions()
        {
            var options = new UHttpClientOptions
            {
                Transport = new MockTransport(),
                FollowRedirects = true,
                MaxRedirects = 4,
                Interceptors = { new RedirectInterceptor() }
            };

            using var client = new UHttpClient(options.Clone());
            using var request = client.Get(StartUrl);

            Assert.AreEqual(true, request.Metadata[RequestMetadataKeys.FollowRedirects]);
            Assert.AreEqual(4, request.Metadata[RequestMetadataKeys.MaxRedirects]);
        }
    }
}
