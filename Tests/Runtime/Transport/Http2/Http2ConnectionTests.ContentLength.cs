using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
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
    /// #715: content-length is transport-owned on HTTP/2 as on HTTP/1.1. The caller's value is dropped,
    /// the body's known length is sent (RFC 9110 Section 8.6), and both protocols send the same value
    /// for the same request, so a stale caller value never makes an HTTP/2 request malformed
    /// (RFC 9113 Section 8.1.1).
    /// </summary>
    public partial class Http2ConnectionTests
    {
        private static readonly byte[] s_contentLengthBody = Encoding.ASCII.GetBytes("hello");

        // expected: the single content-length value both protocols send, or null for none.
        [TestCase("buffered", "99", "5")]
        [TestCase("known-length-stream", "1", "5")]
        [TestCase("unknown-length-stream", "3", null)]
        [TestCase("empty-post", "9", "0")]
        [TestCase("get-without-body", "4", null)]
        public void SendRequest_ContentLength_IsTransportOwned_AndMatchesHttp11(
            string scenario, string callerValue, string expected)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var request = BuildContentLengthRequest(scenario, callerValue);
                var responseTask = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();

                var headers = await ReadHeaderBlockAsync(serverCodec, cts.Token);
                var decoded = new HpackDecoder().Decode(headers.Block, 0, headers.Block.Length);
                var h2Values = decoded.Where(h => h.Name == "content-length").Select(h => h.Value).ToArray();
                CollectionAssert.AreEqual(expected == null ? Array.Empty<string>() : new[] { expected }, h2Values,
                    "HTTP/2 content-length for " + scenario);

                long dataBytes = 0;
                bool endStream = headers.EndStream;
                while (!endStream)
                {
                    var frame = await serverCodec.ReadFrameAsync(16384, cts.Token);
                    if (frame.Type != Http2FrameType.Data || frame.StreamId != headers.StreamId)
                        continue;
                    dataBytes += frame.Length;
                    endStream = frame.HasFlag(Http2FrameFlags.EndStream);
                }

                // RFC 9113 Section 8.1.1: a sent content-length equals the DATA total.
                if (expected != null)
                    Assert.AreEqual(long.Parse(expected, CultureInfo.InvariantCulture), dataBytes, "DATA total for " + scenario);

                await serverCodec.WriteFrameAsync(
                    BuildResponseHeadersFrame(headers.StreamId, 200, endStream: true), cts.Token);
                using var response = await responseTask;
                Assert.AreEqual(200, (int)response.StatusCode);

                // The same request on HTTP/1.1 carries the same single value (one shared decision).
                var h1Request = BuildContentLengthRequest(scenario, callerValue);
                var h1Values = await SerializeHttp11ContentLengthsAsync(h1Request);
                CollectionAssert.AreEqual(h2Values, h1Values, "HTTP/1.1 Content-Length for " + scenario);
            });
        }

        private static UHttpRequest BuildContentLengthRequest(string scenario, string callerContentLength)
        {
            var method = scenario == "get-without-body" ? HttpMethod.GET : HttpMethod.POST;
            var request = new UHttpRequest(method, new Uri("https://test.example.com/upload"));
            request.Headers.Set("Content-Length", callerContentLength);
            switch (scenario)
            {
                case "buffered":
                    request.WithBody(s_contentLengthBody);
                    break;
                case "known-length-stream":
                    request.WithBodyFactory(
                        _ => new ValueTask<Stream>(new MemoryStream(s_contentLengthBody, writable: false)),
                        s_contentLengthBody.Length);
                    break;
                case "unknown-length-stream":
                    request.WithBodyFactory(
                        _ => new ValueTask<Stream>(new MemoryStream(s_contentLengthBody, writable: false)));
                    break;
                case "empty-post":
                case "get-without-body":
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
            }

            return request;
        }

        private static async Task<string[]> SerializeHttp11ContentLengthsAsync(UHttpRequest request)
        {
            using var ms = new MemoryStream();
            await Http11RequestSerializer.SerializeAsync(request, ms, CancellationToken.None);
            var text = Encoding.ASCII.GetString(ms.ToArray());
            int end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            Assert.GreaterOrEqual(end, 0, "The serialized request has no end of head.");
            return Regex.Matches(text.Substring(0, end + 2), "\r\nContent-Length: *([^\r]*)(?=\r\n)", RegexOptions.IgnoreCase)
                .Cast<Match>()
                .Select(m => m.Groups[1].Value)
                .ToArray();
        }
    }
}
