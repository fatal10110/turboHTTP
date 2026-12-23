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

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #1729: a response over a local limit (header list, trailer list, interim count) fails only its own
    /// request with a non-retryable LimitExceeded, as on HTTP/1.1 (#644). The refused field block is still
    /// decoded (RFC 9113 Section 10.5.1), so a concurrent stream may reference the entries it added.
    /// </summary>
    public partial class Http2ConnectionTests
    {
        private const int SmallHeaderListLimit = 1024;
        private const string LastFillName = "x-fill-11";
        private static readonly string LastFillValue = new string('v', 100) + "11";

        [Test]
        public void ResponseLimits_HeaderListOverLimit_IsLimitExceeded_AndKeepsTheOtherStream()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(15000);
                var options = new Http2Options { MaxHeaderListSize = SmallHeaderListLimit };
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token, options);
                var serverCodec = new Http2FrameCodec(serverStream);
                using var serverEncoder = new HpackEncoder();

                var (refused, refusedId) = await StartLimitRequestAsync(conn, serverCodec, "/refused", cts.Token);
                var (other, otherId) = await StartLimitRequestAsync(conn, serverCodec, "/other", cts.Token);

                await WriteFieldBlockAsync(serverCodec, Http2FrameType.Headers, refusedId, Array.Empty<byte>(),
                    serverEncoder.Encode(OverLimitFields((":status", "200"))).ToArray(),
                    endStream: true, split: false, cts.Token);

                var ex = await TestHelpers.AssertThrowsInstanceOfAsync<UHttpException>(
                    async () => await WithWatchdogResult(refused, cts.Token));
                AssertNotRetryableLimit(ex, "Response header list size");
                await AssertResetAsync(serverCodec, refusedId, Http2ErrorCode.ProtocolError, cts.Token);

                await AssertOtherStreamCompletesAsync(serverCodec, serverEncoder, other, otherId, cts.Token);
                Assert.IsTrue(conn.IsAlive);
                conn.Dispose();
            });
        }

        [Test]
        public void ResponseLimits_TrailerListOverLimit_IsLimitExceeded_AndKeepsTheOtherStream()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(15000);
                var options = new Http2Options { MaxHeaderListSize = SmallHeaderListLimit };
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token, options);
                var serverCodec = new Http2FrameCodec(serverStream);
                using var serverEncoder = new HpackEncoder();

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/trailers"));
                var refused = conn.SendStreamingRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                int refusedId = (await ReadFrameMatchingAsync(
                    serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token)).StreamId;
                var (other, otherId) = await StartLimitRequestAsync(conn, serverCodec, "/other", cts.Token);

                await WriteFieldBlockAsync(serverCodec, Http2FrameType.Headers, refusedId, Array.Empty<byte>(),
                    serverEncoder.Encode(new List<(string, string)> { (":status", "200") }).ToArray(),
                    endStream: false, split: false, cts.Token);
                await using var response = await WithWatchdogResult(refused, cts.Token);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

                await WriteFieldBlockAsync(serverCodec, Http2FrameType.Headers, refusedId, Array.Empty<byte>(),
                    serverEncoder.Encode(OverLimitFields()).ToArray(),
                    endStream: true, split: false, cts.Token);

                var bodyError = await TestHelpers.AssertThrowsInstanceOfAsync<UHttpException>(
                    async () => await response.Body.ReadAsync(new byte[16], cts.Token));
                AssertNotRetryableLimit(bodyError, "Response header list size");
                var trailerError = await TestHelpers.AssertThrowsInstanceOfAsync<UHttpException>(
                    async () => await response.GetTrailersAsync(cts.Token));
                AssertNotRetryableLimit(trailerError, "Response header list size");
                await AssertResetAsync(serverCodec, refusedId, Http2ErrorCode.ProtocolError, cts.Token);

                await AssertOtherStreamCompletesAsync(serverCodec, serverEncoder, other, otherId, cts.Token);
                Assert.IsTrue(conn.IsAlive);
                conn.Dispose();
            });
        }

        [Test]
        public void ResponseLimits_InterimFlood_IsLimitExceeded_AndKeepsTheOtherStream()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(15000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);
                using var serverEncoder = new HpackEncoder();

                var (refused, refusedId) = await StartLimitRequestAsync(conn, serverCodec, "/refused", cts.Token);
                var (other, otherId) = await StartLimitRequestAsync(conn, serverCodec, "/other", cts.Token);

                for (int i = 0; i <= Http11ResponseParser.Max1xxResponses; i++)
                {
                    // The last one, which is refused, adds the entry the other response references.
                    var fields = new List<(string, string)> { (":status", "103") };
                    if (i == Http11ResponseParser.Max1xxResponses)
                        fields.Add((LastFillName, LastFillValue));
                    await WriteFieldBlockAsync(serverCodec, Http2FrameType.Headers, refusedId, Array.Empty<byte>(),
                        serverEncoder.Encode(fields).ToArray(), endStream: false, split: false, cts.Token);
                }

                var ex = await TestHelpers.AssertThrowsInstanceOfAsync<UHttpException>(
                    async () => await WithWatchdogResult(refused, cts.Token));
                AssertNotRetryableLimit(ex, "Too many 1xx interim responses");
                await AssertResetAsync(serverCodec, refusedId, Http2ErrorCode.ProtocolError, cts.Token);

                await AssertOtherStreamCompletesAsync(serverCodec, serverEncoder, other, otherId, cts.Token);
                Assert.IsTrue(conn.IsAlive);
                conn.Dispose();
            });
        }

        private static async Task<(Task<UHttpResponse> Response, int StreamId)> StartLimitRequestAsync(
            Http2Connection conn, Http2FrameCodec serverCodec, string path, CancellationToken ct)
        {
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com" + path));
            var task = conn.SendRequestAsync(request, new RequestContext(request), ct).AsTask();
            var headers = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, ct);
            return (task, headers.StreamId);
        }

        // Twelve fields of about 143 bytes each: over SmallHeaderListLimit, within the dynamic table.
        private static List<(string, string)> OverLimitFields(params (string, string)[] leading)
        {
            var fields = new List<(string, string)>(leading);
            for (int i = 0; i < 12; i++)
                fields.Add(("x-fill-" + i, new string('v', 100) + i));
            Assert.AreEqual((LastFillName, LastFillValue), fields[fields.Count - 1]);
            return fields;
        }

        // The response names an entry only the refused block added, so it decodes only if that block did.
        private static async Task AssertOtherStreamCompletesAsync(
            Http2FrameCodec serverCodec, HpackEncoder serverEncoder, Task<UHttpResponse> response, int streamId,
            CancellationToken ct)
        {
            var block = serverEncoder.Encode(new List<(string, string)>
            {
                (":status", "200"),
                (LastFillName, LastFillValue)
            }).ToArray();
            Assert.Less(block.Length, 8, "the field must be an indexed reference (RFC 7541 Section 6.1)");
            await WriteFieldBlockAsync(serverCodec, Http2FrameType.Headers, streamId, Array.Empty<byte>(), block,
                endStream: true, split: false, ct);

            var result = await WithWatchdogResult(response, ct);
            Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
            Assert.AreEqual(LastFillValue, result.Headers.Get(LastFillName));
        }

        private static void AssertNotRetryableLimit(UHttpException ex, string expectedText)
        {
            Assert.AreEqual(UHttpErrorType.LimitExceeded, ex.HttpError.Type, ex.ToString());
            Assert.IsFalse(ex.HttpError.IsRetryable());
            StringAssert.Contains(expectedText, ex.HttpError.Message);
            StringAssert.DoesNotContain("Malformed", ex.HttpError.Message);
        }
    }
}
