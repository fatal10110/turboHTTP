using System;
using System.Collections.Generic;
using NUnit.Framework;
using TurboHTTP.Auth;
using TurboHTTP.Cache;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #505: a user decorator around <see cref="CacheInterceptor"/> (for example a per-host enable switch)
    /// forwards the wrapped interceptor's role through the public <see cref="IInterceptorRole"/> contract,
    /// so the ordering rules still reject the cache outside <see cref="AuthInterceptor"/>.
    /// </summary>
    [TestFixture]
    public class InterceptorOrderWrappedCacheTests
    {
        [Test]
        public void WrappedCache_OutsideAuth_IsRejectedAtConstruction()
        {
            using var cache = new CacheInterceptor(new CachePolicy());

            var ex = Assert.Throws<ArgumentException>(() => CreateClient(
                new ForwardingWrapper(cache),
                new AuthInterceptor(new StaticTokenProvider("secret-token"))));

            StringAssert.Contains(nameof(ForwardingWrapper), ex.Message);
            StringAssert.Contains(nameof(AuthInterceptor), ex.Message);
            StringAssert.DoesNotContain("secret-token", ex.Message);
        }

        [Test]
        public void WrappedCache_InsideAuth_IsAccepted()
        {
            using var cache = new CacheInterceptor(new CachePolicy());

            using (CreateClient(
                new AuthInterceptor(new StaticTokenProvider("secret-token")),
                new ForwardingWrapper(cache)))
            {
            }
        }

        [Test]
        public void Wrapper_ForwardsTheCacheRole()
        {
            using var cache = new CacheInterceptor(new CachePolicy());

            Assert.AreEqual(InterceptorRole.Cache, ((IInterceptorRole)new ForwardingWrapper(cache)).Role);
        }

        private static UHttpClient CreateClient(params IHttpInterceptor[] interceptors)
        {
            return new UHttpClient(new UHttpClientOptions
            {
                Transport = new MockTransport(),
                DisposeTransport = true,
                Interceptors = new List<IHttpInterceptor>(interceptors)
            });
        }

        /// <summary>
        /// A third-party decorator: it uses only the public Core API and returns the wrapped interceptor's
        /// role, as <see cref="IInterceptorRole"/> asks decorators to do.
        /// </summary>
        private sealed class ForwardingWrapper : IHttpInterceptor, IInterceptorRole
        {
            private readonly IHttpInterceptor _inner;

            public ForwardingWrapper(IHttpInterceptor inner)
            {
                _inner = inner;
            }

            public InterceptorRole Role => _inner is IInterceptorRole role ? role.Role : InterceptorRole.None;

            public DispatchFunc Wrap(DispatchFunc next)
            {
                return _inner.Wrap(next);
            }
        }
    }
}
