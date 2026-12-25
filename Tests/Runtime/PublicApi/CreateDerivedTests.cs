using System;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.PublicApi
{
    /// <summary><see cref="UHttpRequest.CreateDerived()"/> and its timeout overload (#76, #793).</summary>
    [TestFixture]
    public class CreateDerivedTests
    {
        private const int BodyLength = 32;
        private const byte BodyByte = 0x5A;

        [Test]
        public void CreateDerived_CopiesHeadersAndMetadata_AndSharesTheBody()
        {
            using var request = new UHttpRequest(HttpMethod.PUT, new Uri(PublicApiClient.Url), body: new byte[] { 1, 2 })
                .WithHeader("X-Shared", "original")
                .WithMetadata("key", "original")
                .WithTimeout(TimeSpan.FromSeconds(7));

            using var derived = request.CreateDerived();

            Assert.AreNotSame(request, derived);
            Assert.AreEqual(HttpMethod.PUT, derived.Method);
            Assert.AreEqual(request.Uri, derived.Uri);
            Assert.AreEqual(TimeSpan.FromSeconds(7), derived.Timeout);
            Assert.AreSame(request.Content, derived.Content);
            Assert.AreEqual("original", derived.Headers.Get("X-Shared"));
            Assert.AreEqual("original", derived.Metadata["key"]);

            derived.WithHeader("X-Shared", "derived").WithHeader("X-New", "1").WithMetadata("key", "derived");

            Assert.AreEqual("original", request.Headers.Get("X-Shared"));
            Assert.IsNull(request.Headers.Get("X-New"));
            Assert.AreEqual("original", request.Metadata["key"]);
        }

        [Test]
        public void DisposingTheDerivedRequest_LeavesTheSharedBodyToTheOriginal()
        {
            var owner = new ProbeMemoryOwner(BodyLength, BodyByte);
            using (var request = CreateRequest(owner))
            {
                request.CreateDerived().Dispose();
                request.CreateDerived().CreateDerived().Dispose();

                Assert.AreEqual(0, owner.DisposeCount);
                Assert.IsTrue(PublicApiClient.HasBody(request, BodyLength, BodyByte));
            }

            Assert.AreEqual(1, owner.DisposeCount);
        }

        [Test]
        public void ReplacingTheBodyOfTheDerivedRequest_OwnsOnlyTheNewBody()
        {
            var sharedOwner = new ProbeMemoryOwner(BodyLength, BodyByte);
            var ownOwner = new ProbeMemoryOwner(BodyLength, 0x11);
            using var request = CreateRequest(sharedOwner);

            var derived = request.CreateDerived().WithLeasedBody(ownOwner, BodyLength);

            Assert.AreEqual(0, sharedOwner.DisposeCount, "replacing the body must not release the original's");
            derived.Dispose();
            derived.Dispose();
            Assert.AreEqual(1, ownOwner.DisposeCount);
            Assert.AreEqual(0, sharedOwner.DisposeCount);
            Assert.IsTrue(PublicApiClient.HasBody(request, BodyLength, BodyByte));
        }

        [Test]
        public void DisposedRequest_CannotBeDerived()
        {
            var request = new UHttpRequest(HttpMethod.GET, new Uri(PublicApiClient.Url));
            request.Dispose();

            Assert.Throws<ObjectDisposedException>(() => request.CreateDerived());
            Assert.Throws<ObjectDisposedException>(() => request.CreateDerived(TimeSpan.FromSeconds(1)));
        }

        [Test]
        public void CreateDerivedWithTimeout_DoesNotMarkTheTimeoutAsTheCallersChoice()
        {
            using var request = new UHttpRequest(HttpMethod.GET, new Uri(PublicApiClient.Url));

            using var derived = request.CreateDerived(TimeSpan.FromSeconds(3));

            Assert.AreEqual(TimeSpan.FromSeconds(3), derived.Timeout);
            Assert.IsFalse(derived.Metadata.ContainsKey(RequestMetadataKeys.ExplicitTimeout));
            Assert.AreNotEqual(TimeSpan.FromSeconds(3), request.Timeout);
        }

        [Test]
        public void CreateDerivedWithTimeout_KeepsTheExplicitMarkOfTheOriginal()
        {
            using var request = new UHttpRequest(HttpMethod.GET, new Uri(PublicApiClient.Url))
                .WithTimeout(TimeSpan.FromSeconds(9));

            using var derived = request.CreateDerived(TimeSpan.FromSeconds(3));

            Assert.AreEqual(TimeSpan.FromSeconds(3), derived.Timeout);
            Assert.AreEqual(true, derived.Metadata[RequestMetadataKeys.ExplicitTimeout]);
            Assert.AreEqual(TimeSpan.FromSeconds(9), request.Timeout);
        }

        // Ticks in [TestCase], not a TestCaseSource method: managed stripping at High removes a source method
        // of this assembly that only nameof names (#1906).
        [TestCase(0L)]
        [TestCase(-TimeSpan.TicksPerSecond)]
        [TestCase((int.MaxValue + 1L) * TimeSpan.TicksPerMillisecond)]
        [TestCase(long.MaxValue)] // TimeSpan.MaxValue
        public void CreateDerivedWithTimeout_RejectsWhatWithTimeoutRejects(long timeoutTicks)
        {
            var timeout = TimeSpan.FromTicks(timeoutTicks);
            using var request = new UHttpRequest(HttpMethod.GET, new Uri(PublicApiClient.Url));

            var error = Assert.Throws<ArgumentOutOfRangeException>(() => request.CreateDerived(timeout));

            Assert.AreEqual("timeout", error.ParamName);
            Assert.Throws<ArgumentOutOfRangeException>(() => request.WithTimeout(timeout));
        }

        [Test]
        public void CreateDerivedWithTimeout_AcceptsTheLimitAndInfinite()
        {
            using var request = new UHttpRequest(HttpMethod.GET, new Uri(PublicApiClient.Url));

            Assert.AreEqual(Timeout.InfiniteTimeSpan, request.CreateDerived(Timeout.InfiniteTimeSpan).Timeout);
            Assert.AreEqual(
                TimeSpan.FromMilliseconds(int.MaxValue),
                request.CreateDerived(TimeSpan.FromMilliseconds(int.MaxValue)).Timeout);
        }

        /// <summary>The documented reason to hand a derived request to <c>next</c>, never to a client.</summary>
        [Test]
        public void DerivedRequestSentThroughAClient_GetsTheClientsDefaultTimeout()
        {
            AssertAsync.Run(async () =>
            {
                var sentTimeout = TimeSpan.Zero;
                using var client = PublicApiClient.Create(async (request, handler, context, ct) =>
                {
                    sentTimeout = request.Timeout;
                    handler.OnRequestStart(request, context);
                    await handler.OnResponseStartAsync(200, new HttpHeaders(), new ProbeResponseBody(), context);
                });
                using var original = new UHttpRequest(HttpMethod.GET, new Uri(PublicApiClient.Url));
                using var derived = original.CreateDerived(TimeSpan.FromSeconds(3));

                (await client.SendBufferedAsync(derived)).Dispose();

                Assert.AreEqual(new UHttpClientOptions().DefaultTimeout, sentTimeout);
            });
        }

        /// <summary>The documented trailer rule: trailers live on the body, which the copy shares.</summary>
        [Test]
        public void RequestTrailersOnADerivedRequest_AreSharedUntilItHasItsOwnBody()
        {
            using var request = new UHttpRequest(HttpMethod.POST, new Uri(PublicApiClient.Url), body: new byte[] { 1 });

            using (var ownBody = request.CreateDerived().WithBody(new byte[] { 2 }))
            {
                ownBody.WithRequestTrailers(new[] { "X-Checksum" }, () => new HttpHeaders());
                using var unaffected = request.CreateDerived();
                Assert.IsNull(unaffected.Headers.Get("Trailer"));
            }

            using (var sharedBody = request.CreateDerived())
            {
                sharedBody.WithRequestTrailers(new[] { "X-Checksum" }, () => new HttpHeaders());
                using var affected = request.CreateDerived();
                Assert.AreEqual("X-Checksum", affected.Headers.Get("Trailer"));
            }
        }

        private static UHttpRequest CreateRequest(ProbeMemoryOwner owner) =>
            new UHttpRequest(HttpMethod.POST, new Uri(PublicApiClient.Url)).WithLeasedBody(owner, BodyLength);
    }
}
