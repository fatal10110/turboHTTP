using System;
using System.IO;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// The HTTP/1.1 stale-connection retry decisions as one object (#675), without a pool or socket:
    /// RFC 9112 Section 9.3.1 (a reused connection the server closed while idle) and RFC 9110
    /// Section 9.2.2 (which requests may be sent again).
    /// </summary>
    [TestFixture]
    public class Http11StaleRetryPolicyTests
    {
        private static readonly Uri Target = new Uri("http://example.test/r");
        private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(3);

        [Test]
        public void FirstByteTimeout_ArmedOnlyForReusedIdempotentReplayableRequests()
        {
            var policy = new Http11StaleRetryPolicy(Watchdog);
            var get = new UHttpRequest(HttpMethod.GET, Target);
            var post = new UHttpRequest(HttpMethod.POST, Target).WithBody("x");
            var nonReplayablePut = new UHttpRequest(HttpMethod.PUT, Target)
                .WithStreamBody(new NonSeekableStream(), 1);

            Assert.AreEqual(Watchdog, policy.GetFirstByteTimeout(connectionIsReused: true, get));
            Assert.AreEqual(Timeout.InfiniteTimeSpan, policy.GetFirstByteTimeout(connectionIsReused: false, get));
            Assert.AreEqual(Timeout.InfiniteTimeSpan, policy.GetFirstByteTimeout(connectionIsReused: true, post));
            Assert.AreEqual(Timeout.InfiniteTimeSpan, policy.GetFirstByteTimeout(connectionIsReused: true, nonReplayablePut));
        }

        [Test]
        public void ShouldRetry_StaleFailureOnReusedConnection_RetriesReplayableRequests()
        {
            var policy = new Http11StaleRetryPolicy(Watchdog);
            var get = new UHttpRequest(HttpMethod.GET, Target);
            var stale = new IOException("connection reset");

            Assert.IsTrue(policy.ShouldRetryOnNewConnection(stale, connectionIsReused: true, get, new Http11RequestWriteState()));
            // A fresh connection is not stale: its failure is the answer.
            Assert.IsFalse(policy.ShouldRetryOnNewConnection(stale, connectionIsReused: false, get, new Http11RequestWriteState()));
            // A request fault (not a connection failure) is never retried (#666, #669).
            Assert.IsFalse(policy.ShouldRetryOnNewConnection(
                new InvalidOperationException("bad request shape"), connectionIsReused: true, get, new Http11RequestWriteState()));
            // EOF before the status line is the idle-close case.
            Assert.IsTrue(policy.ShouldRetryOnNewConnection(
                new Http11ResponseException(Http11FailureKind.ClosedBeforeStatusLine, "closed"), connectionIsReused: true, get, new Http11RequestWriteState()));
        }

        [Test]
        public void CanReplay_NonIdempotentOnlyBeforeTheServerCouldHaveItAll()
        {
            var post = new UHttpRequest(HttpMethod.POST, Target).WithBody("x");

            Assert.IsTrue(Http11StaleRetryPolicy.CanReplay(post, new Http11RequestWriteState()));

            var bodyStarted = new Http11RequestWriteState();
            bodyStarted.MarkBodyWriteStarted();
            Assert.IsFalse(Http11StaleRetryPolicy.CanReplay(post, bodyStarted));

            var bodilessPost = new UHttpRequest(HttpMethod.POST, Target);
            var headWritten = new Http11RequestWriteState();
            headWritten.MarkMessageWritten();
            Assert.IsFalse(Http11StaleRetryPolicy.CanReplay(bodilessPost, headWritten));

            Assert.IsFalse(Http11StaleRetryPolicy.CanReplay(post, writeState: null));
        }

        [Test]
        public void CommittedNonReplayableBody_SurfacesAsNetworkErrorUnlessTheTransportCancelled()
        {
            var put = new UHttpRequest(HttpMethod.PUT, Target)
                .WithStreamBody(new NonSeekableStream(), 1);
            var committed = new Http11RequestWriteState();
            committed.MarkBodyWriteStarted();
            var reset = new IOException("connection reset");

            Assert.IsTrue(Http11StaleRetryPolicy.ShouldSurfaceCommittedNonReplayableBodyFailure(
                put, committed, CancellationToken.None, reset));
            Assert.IsFalse(Http11StaleRetryPolicy.ShouldSurfaceCommittedNonReplayableBodyFailure(
                put, new Http11RequestWriteState(), CancellationToken.None, reset));
            Assert.IsFalse(Http11StaleRetryPolicy.ShouldSurfaceCommittedNonReplayableBodyFailure(
                put, committed, new CancellationToken(canceled: true), reset));

            var surfaced = Http11StaleRetryPolicy.CreateCommittedNonReplayableBodyFailure(reset);
            Assert.AreEqual(UHttpErrorType.NetworkError, surfaced.HttpError.Type);
            Assert.AreSame(reset, surfaced.InnerException);
        }

        private sealed class NonSeekableStream : MemoryStream
        {
            public NonSeekableStream()
                : base(new byte[] { 1 }, writable: false)
            {
            }

            public override bool CanSeek => false;
        }
    }
}
