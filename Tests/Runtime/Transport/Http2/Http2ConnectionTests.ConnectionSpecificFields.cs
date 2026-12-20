using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport.Http2
{
    public partial class Http2ConnectionTests
    {
        // --- #701: one connection-specific field list for HTTP/2 send and receive (RFC 9113 Section 8.2.2) ---

        [TestCase("connection")]
        [TestCase("Connection")]
        [TestCase("keep-alive")]
        [TestCase("KEEP-ALIVE")]
        [TestCase("proxy-connection")]
        [TestCase("Proxy-Connection")]
        [TestCase("transfer-encoding")]
        [TestCase("Transfer-Encoding")]
        [TestCase("upgrade")]
        [TestCase("UpGrade")]
        public void ConnectionSpecificFields_SharedList_CoversSendAndReceive(string name)
        {
            Assert.IsTrue(ResponseFieldValidator.IsConnectionSpecificField(name));
            Assert.IsTrue(Http2Connection.IsHttp2ForbiddenHeader(name), "the send side uses the same list");
        }

        [TestCase("te")]
        [TestCase("content-length")]
        [TestCase("x-connection")]
        [TestCase("connections")]
        [TestCase("upgrade-insecure-requests")]
        [TestCase("")]
        [TestCase(null)]
        public void ConnectionSpecificFields_OtherNames_AreNotConnectionSpecific(string name)
        {
            Assert.IsFalse(ResponseFieldValidator.IsConnectionSpecificField(name));
        }

        [Test]
        public void ConnectionSpecificFields_Host_IsDroppedOnSendOnly()
        {
            // :authority carries the host on HTTP/2; a "host" response field is not connection-specific.
            Assert.IsTrue(Http2Connection.IsHttp2ForbiddenHeader("Host"));
            Assert.IsFalse(ResponseFieldValidator.IsConnectionSpecificField("host"));
        }

        [Test]
        public void ConnectionSpecificFields_RequestHeaders_AreNotSentInAnyCase()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);
                var requestDecoder = new HpackDecoder();

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/fields"));
                request.Headers.Add("Connection", "keep-alive");
                request.Headers.Add("KEEP-ALIVE", "timeout=5");
                request.Headers.Add("Proxy-Connection", "keep-alive");
                request.Headers.Add("Upgrade", "h2c");
                request.Headers.Add("X-Kept", "1");
                var task = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();

                var headers = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);
                var names = requestDecoder.Decode(headers.Payload, 0, headers.Length).Select(h => h.Name).ToList();
                CollectionAssert.Contains(names, "x-kept");
                foreach (var name in names)
                    Assert.IsFalse(ResponseFieldValidator.IsConnectionSpecificField(name), name + " was sent");

                await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(headers.StreamId, 200, endStream: true), cts.Token);
                await WithWatchdog(task, cts.Token);
                conn.Dispose();
            });
        }

        [TestCase("a,b")]
        [TestCase("a;b")]
        [TestCase("a=b")]
        [TestCase("a\"b")]
        public void ConnectionSpecificFields_NonTokenResponseFieldName_IsRejected(string name)
        {
            var verdict = ResponseFieldValidator.Validate(
                name, "v", ResponseFieldProtocol.Http2, ResponseFieldSection.Header, out var reason);
            Assert.AreEqual(ResponseFieldVerdict.Reject, verdict);
            Assert.IsNotNull(reason);
        }

        [Test]
        public void ConnectionSpecificFields_NonTokenResponseFieldName_IsStreamErrorProtocolError()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/a-comma-b"));
                var task = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                var headers = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);

                await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(headers.StreamId, 200,
                    new Dictionary<string, string> { ["a,b"] = "v" }, endStream: true), cts.Token);

                var ex = await TestHelpers.AssertThrowsInstanceOfAsync<UHttpException>(async () => await task);
                StringAssert.Contains("Malformed HTTP/2 response", ex.HttpError.Message);
                await AssertResetAsync(serverCodec, headers.StreamId, Http2ErrorCode.ProtocolError, cts.Token);
                Assert.IsTrue(conn.IsAlive, "a malformed response fails only its stream");
                conn.Dispose();
            });
        }
    }
}
