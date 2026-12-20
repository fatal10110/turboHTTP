using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// Response validation on HTTP/2: malformed-response messages never echo peer-controlled :status
    /// values or raw pseudo-header names (#698), interim 1xx responses are bounded per stream like
    /// HTTP/1.1 (#700, RFC 9113 Section 8.1), and a ':' inside a regular field name makes the response
    /// malformed (#702, RFC 9113 Section 8.2.1).
    /// </summary>
    public partial class Http2ConnectionTests
    {
        private const int MaxMalformedMessageLength = 256;

        // --- #698: no peer-controlled text in malformed-response messages ---

        [Test]
        public void ResponseValidation_HostileStatusValue_MessageDoesNotEchoValue()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/hostile-status"));
                var responseTask = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                var headers = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);

                string hostileStatus = "200\r\n[ERROR] forged" + new string('9', 1000);
                await serverCodec.WriteFrameAsync(BuildFieldsFrame(headers.StreamId,
                    new List<(string, string)> { (":status", hostileStatus) }, endStream: true), cts.Token);

                var ex = await TestHelpers.AssertThrowsInstanceOfAsync<UHttpException>(
                    async () => await WithWatchdogResult(responseTask, cts.Token));
                StringAssert.Contains("Invalid :status value", ex.HttpError.Message);
                StringAssert.DoesNotContain("forged", ex.HttpError.Message);
                AssertSafeMalformedMessage(ex);

                await AssertResetAsync(serverCodec, headers.StreamId, Http2ErrorCode.ProtocolError, cts.Token);
                Assert.IsTrue(conn.IsAlive);
                conn.Dispose();
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ResponseValidation_HostilePseudoHeaderName_MessageIsSanitizedAndBounded(bool inTrailers)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/hostile-pseudo"));
                var responseTask = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                var headers = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);

                string hostileName = ":x\r\n[ERROR] forged\u0007" + new string('a', 1000);
                if (inTrailers)
                {
                    await serverCodec.WriteFrameAsync(BuildFieldsFrame(headers.StreamId,
                        new List<(string, string)> { (":status", "200") }, endStream: false), cts.Token);
                    await serverCodec.WriteFrameAsync(BuildFieldsFrame(headers.StreamId,
                        new List<(string, string)> { (hostileName, "v") }, endStream: true), cts.Token);
                }
                else
                {
                    await serverCodec.WriteFrameAsync(BuildFieldsFrame(headers.StreamId,
                        new List<(string, string)> { (":status", "200"), (hostileName, "v") }, endStream: true),
                        cts.Token);
                }

                var ex = await TestHelpers.AssertThrowsInstanceOfAsync<UHttpException>(
                    async () => await WithWatchdogResult(responseTask, cts.Token));
                StringAssert.Contains("Unexpected pseudo-header", ex.HttpError.Message);
                AssertSafeMalformedMessage(ex);

                await AssertResetAsync(serverCodec, headers.StreamId, Http2ErrorCode.ProtocolError, cts.Token);
                Assert.IsTrue(conn.IsAlive);
                conn.Dispose();
            });
        }

        [TestCase(":path", ":path")]
        [TestCase(":x\r\ny", ":x??y")]
        [TestCase("", "")]
        public void DescribePeerFieldName_KeepsOnlyVisibleAscii(string name, string expected)
        {
            Assert.AreEqual(expected, Http2Connection.DescribePeerFieldName(name));
        }

        [Test]
        public void DescribePeerFieldName_NonAsciiAndTrailingNul_AreReplaced()
        {
            // Not a [TestCase] argument: IL2CPP drops a trailing NUL from an attribute string; a NUL in a
            // method-body literal survives (#1514, #321).
            Assert.AreEqual(":??", Http2Connection.DescribePeerFieldName(":é" + (char)0));
        }

        [Test]
        public void DescribePeerFieldName_LongName_IsTruncated()
        {
            string described = Http2Connection.DescribePeerFieldName(":" + new string('a', 5000));
            Assert.LessOrEqual(described.Length, 40);
            StringAssert.StartsWith(":aaa", described);
            StringAssert.EndsWith("...", described);
        }

        // --- #700: interim responses are bounded per stream (RFC 9113 Section 8.1) ---

        [Test]
        public void ResponseValidation_InterimResponsesAtBound_SucceedOnEveryStream()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                // Two sequential requests: the pooled stream's counter must restart for the second one.
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    var request = new UHttpRequest(HttpMethod.GET,
                        new Uri("https://test.example.com/interim-at-bound-" + attempt));
                    var responseTask = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                    var headers = await ReadFrameMatchingAsync(
                        serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);

                    for (int i = 0; i < Http11ResponseParser.Max1xxResponses; i++)
                    {
                        await serverCodec.WriteFrameAsync(
                            BuildResponseHeadersFrame(headers.StreamId, 103, endStream: false), cts.Token);
                    }

                    await serverCodec.WriteFrameAsync(
                        BuildResponseHeadersFrame(headers.StreamId, 204, endStream: true), cts.Token);

                    var response = await WithWatchdogResult(responseTask, cts.Token);
                    Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
                    response.Dispose();
                }

                Assert.IsTrue(conn.IsAlive);
                conn.Dispose();
            });
        }

        [Test]
        public void ResponseValidation_InterimResponsesOverBound_FailStreamWithProtocolError()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/interim-flood"));
                var responseTask = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                var headers = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);

                for (int i = 0; i <= Http11ResponseParser.Max1xxResponses; i++)
                {
                    await serverCodec.WriteFrameAsync(
                        BuildResponseHeadersFrame(headers.StreamId, 103, endStream: false), cts.Token);
                }

                var ex = await TestHelpers.AssertThrowsInstanceOfAsync<UHttpException>(
                    async () => await WithWatchdogResult(responseTask, cts.Token));
                Assert.AreEqual(UHttpErrorType.NetworkError, ex.HttpError.Type);
                StringAssert.Contains("Malformed HTTP/2 response", ex.HttpError.Message);
                StringAssert.Contains("Too many 1xx interim responses", ex.HttpError.Message);

                await AssertResetAsync(serverCodec, headers.StreamId, Http2ErrorCode.ProtocolError, cts.Token);
                Assert.IsTrue(conn.IsAlive, "the interim flood fails only its stream");
                conn.Dispose();
            });
        }

        // --- #702: ':' after the first character of a field name (RFC 9113 Section 8.2.1) ---

        [TestCase("x:y")]
        [TestCase("set-cookie:x")]
        [TestCase("x:")]
        public void ResponseValidation_ColonInsideFieldName_IsStreamErrorProtocolError(string fieldName)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/colon-name"));
                var responseTask = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                var headers = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);

                await serverCodec.WriteFrameAsync(BuildFieldsFrame(headers.StreamId,
                    new List<(string, string)> { (":status", "200"), (fieldName, "v") }, endStream: true), cts.Token);

                var ex = await TestHelpers.AssertThrowsInstanceOfAsync<UHttpException>(
                    async () => await WithWatchdogResult(responseTask, cts.Token));
                StringAssert.Contains("Malformed HTTP/2 response", ex.HttpError.Message);

                await AssertResetAsync(serverCodec, headers.StreamId, Http2ErrorCode.ProtocolError, cts.Token);
                Assert.IsTrue(conn.IsAlive);
                conn.Dispose();
            });
        }

        [TestCase("x:y", false)]
        [TestCase("set-cookie:x", false)]
        [TestCase("x:y", true)]
        public void ResponseFieldValidator_ColonInsideHttp2FieldName_Rejects(string name, bool trailer)
        {
            var section = trailer ? ResponseFieldSection.Trailer : ResponseFieldSection.Header;
            var verdict = ResponseFieldValidator.Validate(name, "v", ResponseFieldProtocol.Http2, section, out var reason);
            Assert.AreEqual(ResponseFieldVerdict.Reject, verdict);
            Assert.IsNotNull(reason);
        }

        private static Http2Frame BuildFieldsFrame(int streamId, List<(string, string)> fields, bool endStream)
        {
            byte[] block = Http2CodecTestConveniences.EncodeHeaderBlock(fields);
            return new Http2Frame
            {
                Type = Http2FrameType.Headers,
                Flags = endStream ? Http2FrameFlags.EndHeaders | Http2FrameFlags.EndStream : Http2FrameFlags.EndHeaders,
                StreamId = streamId,
                Payload = block,
                Length = block.Length
            };
        }

        private static void AssertSafeMalformedMessage(UHttpException ex)
        {
            foreach (string message in new[] { ex.HttpError.Message, ex.Message })
            {
                Assert.LessOrEqual(message.Length, MaxMalformedMessageLength, message);
                foreach (char c in message)
                    Assert.IsFalse(char.IsControl(c), "control character " + (int)c + " in message");
            }
        }
    }
}
