using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Middleware;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// #780: every redirect refusal is a non-retryable <see cref="UHttpErrorType.InvalidRequest"/> whose
    /// <see cref="UHttpError.RedirectRefusal"/> names the reason, so callers need no message text. The other
    /// two classes of the issue (over a configured cap, malformed content) are in
    /// <see cref="DecompressionErrorMappingTests"/>.
    /// </summary>
    [TestFixture]
    public class RedirectRefusalReasonTests
    {
        private const string Password = "PASS-SECRET-780";
        private const string Token = "TOKEN-SECRET-780";

        [Test]
        public void HopLimit_ReportsHopLimitExceeded()
        {
            var hop = 0;
            var error = RunExpectingError(
                new RedirectInterceptor(defaultMaxRedirects: 2),
                Get(),
                HttpStatusCode.Found,
                req => "/hop" + (++hop) + "?token=" + Token);

            AssertRefusal(error, RedirectRefusalReason.HopLimitExceeded);
        }

        [Test]
        public void Loop_ReportsLoopDetected()
        {
            var error = RunExpectingError(
                new RedirectInterceptor(),
                Get(),
                HttpStatusCode.Found,
                req => (req.Uri.AbsolutePath == "/a" ? "/b" : "/a") + "?token=" + Token);

            AssertRefusal(error, RedirectRefusalReason.LoopDetected);
        }

        [Test]
        public void HttpsToHttp_ReportsHttpsDowngrade()
        {
            var error = RunExpectingError(
                new RedirectInterceptor(),
                Get(),
                HttpStatusCode.Found,
                req => "http://user:" + Password + "@example.test/plain?token=" + Token);

            AssertRefusal(error, RedirectRefusalReason.HttpsDowngrade);
        }

        [Test]
        public void BodyThatCannotBeResent_ReportsNonReplayableBody()
        {
            var bytes = Encoding.UTF8.GetBytes("stream-body");
            using var stream = new NonSeekableStream(bytes);
            var request = new UHttpRequest(HttpMethod.POST, new Uri("https://example.test/start?token=" + Token))
                .WithStreamBody(stream, bytes.Length, leaveOpen: true);

            var error = RunExpectingError(
                new RedirectInterceptor(),
                request,
                HttpStatusCode.TemporaryRedirect,
                req => "/next?token=" + Token);

            AssertRefusal(error, RedirectRefusalReason.NonReplayableBody);
        }

        [Test]
        public void MalformedLocation_ReportsInvalidLocation()
        {
            var error = RunExpectingError(
                new RedirectInterceptor(),
                Get(),
                HttpStatusCode.Found,
                req => "http://user:" + Password + "@[bad/?token=" + Token);

            AssertRefusal(error, RedirectRefusalReason.InvalidLocation);
        }

        [Test]
        public void InvalidRequestOfAFollowedHop_HasNoRefusalReason()
        {
            var error = RunExpectingError(
                new RedirectInterceptor(),
                Get(),
                HttpStatusCode.Found,
                req => req.Uri.AbsolutePath == "/start"
                    ? "/next"
                    : throw new UHttpException(new UHttpError(UHttpErrorType.InvalidRequest, "rejected by transport")));

            Assert.AreEqual(UHttpErrorType.InvalidRequest, error.HttpError.Type);
            Assert.AreEqual("rejected by transport", error.Message);
            Assert.IsNull(error.HttpError.RedirectRefusal);
        }

        private static UHttpRequest Get()
        {
            return new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/start?token=" + Token));
        }

        private static UHttpException RunExpectingError(
            RedirectInterceptor interceptor,
            UHttpRequest request,
            HttpStatusCode statusCode,
            Func<UHttpRequest, string> location)
        {
            UHttpException error = null;
            AssertAsync.Run(async () =>
            {
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    var headers = new HttpHeaders();
                    headers.Set("Location", location(req));
                    return Task.FromResult(new UHttpResponse(
                        statusCode, headers, Array.Empty<byte>(), ctx.Elapsed, req));
                });
                var pipeline = new TestInterceptorPipeline(new[] { interceptor }, transport);
                error = AssertAsync.ThrowsAsync<UHttpException>(async () =>
                    await pipeline.ExecuteAsync(request, new RequestContext(request)));
            });

            Assert.IsNotNull(error);
            return error;
        }

        private static void AssertRefusal(UHttpException error, RedirectRefusalReason reason)
        {
            Assert.AreEqual(UHttpErrorType.InvalidRequest, error.HttpError.Type);
            Assert.AreEqual(reason, error.HttpError.RedirectRefusal);
            Assert.IsFalse(error.HttpError.IsRetryable());

            var text = error + "\n" + error.HttpError;
            Assert.That(text, Does.Not.Contain(Password));
            Assert.That(text, Does.Not.Contain(Token));
        }

        private sealed class NonSeekableStream : MemoryStream
        {
            public NonSeekableStream(byte[] buffer)
                : base(buffer, writable: false)
            {
            }

            public override bool CanSeek => false;
        }
    }
}
