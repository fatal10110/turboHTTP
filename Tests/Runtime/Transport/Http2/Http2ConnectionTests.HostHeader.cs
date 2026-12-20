using System;
using System.Linq;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #712: a caller Host header overrides the URI authority on HTTP/2 as it does on HTTP/1.1: it is sent as
    /// <c>:authority</c> (RFC 9113 Section 8.3.1) and never as a <c>host</c> field. More than one value, or a
    /// value that is not an authority, fails with InvalidRequest before a stream id is taken.
    /// </summary>
    public partial class Http2ConnectionTests
    {
        [TestCase("api.example.com")]
        [TestCase("api.example.com:8443")]
        [TestCase("[::1]:8443")]
        public void HostHeader_SingleValue_IsSentAsAuthority(string host)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://10.0.0.5/")).WithHeader("Host", host);
                var responseTask = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();

                var headers = await ReadHeaderBlockAsync(serverCodec, cts.Token);
                var decoded = new HpackDecoder().Decode(headers.Block, 0, headers.Block.Length);
                var authority = decoded.Where(h => h.Name == ":authority").Select(h => h.Value).ToList();
                CollectionAssert.AreEqual(new[] { host }, authority);
                Assert.IsFalse(decoded.Any(h => h.Name == "host"), "Host travels as :authority only");

                await serverCodec.WriteFrameAsync(
                    BuildResponseHeadersFrame(headers.StreamId, 200, endStream: true), cts.Token);
                using var response = await responseTask;
                Assert.AreEqual(200, (int)response.StatusCode);
                conn.Dispose();
            });
        }

        [TestCase("user@api.example.com")]
        [TestCase("api example.com")]
        [TestCase("api.example.com/path")]
        [TestCase("münchen.de")]
        public void HostHeader_NotAnAuthority_FailsWithInvalidRequest_AndTakesNoStreamId(string host)
        {
            AssertInvalidHostRejected(request => request.WithHeader("Host", host));
        }

        [Test]
        public void HostHeader_TwoValues_FailsWithInvalidRequest_AndTakesNoStreamId()
        {
            AssertInvalidHostRejected(request =>
            {
                request.Headers.Add("Host", "a.example.com");
                request.Headers.Add("Host", "b.example.com");
            });
        }

        private void AssertInvalidHostRejected(Action<UHttpRequest> setHost)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var bad = new UHttpRequest(HttpMethod.GET, new Uri("https://example.com/"));
                setHost(bad);
                var ex = AssertAsync.ThrowsAsync<UHttpException>(
                    async () => await conn.SendRequestAsync(bad, new RequestContext(bad), cts.Token));
                Assert.AreEqual(UHttpErrorType.InvalidRequest, ex.HttpError.Type, ex.ToString());
                Assert.IsFalse(ex.HttpError.IsRetryable());

                // Nothing was sent or reserved: the next request on the connection still gets stream 1.
                var good = new UHttpRequest(HttpMethod.GET, new Uri("https://example.com/"));
                var responseTask = conn.SendRequestAsync(good, new RequestContext(good), cts.Token).AsTask();
                var headers = await ReadHeaderBlockAsync(serverCodec, cts.Token);
                Assert.AreEqual(1, headers.StreamId);

                await serverCodec.WriteFrameAsync(
                    BuildResponseHeadersFrame(headers.StreamId, 200, endStream: true), cts.Token);
                using var response = await responseTask;
                Assert.AreEqual(200, (int)response.StatusCode);
                conn.Dispose();
            });
        }
    }
}
