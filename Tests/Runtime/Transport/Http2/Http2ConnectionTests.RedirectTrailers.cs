using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Middleware;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #1863 on HTTP/2: a redirect hop to another origin leaves <c>Cookie</c> and the names listed for it out of the
    /// <c>trailer</c> field and out of the trailing HEADERS frame.
    /// </summary>
    public partial class Http2ConnectionTests
    {
        public enum HopBody
        {
            Empty,
            Buffered,
            StreamOfUnknownLength,
            StreamOfKnownLength,
        }

        [Test]
        public void RedirectHop_CrossOrigin_LeavesOriginBoundTrailersOut([Values] HopBody body)
        {
            AssertAsync.Run(async () =>
            {
                var sent = await SendHopAsync(
                    body, crossOrigin: true, "X-Checksum", "cookie", "X-Key", "Last-Seen");

                CollectionAssert.AreEqual(new[] { "X-Checksum, Last-Seen" }, sent.Announced);
                CollectionAssert.AreEqual(
                    new List<(string Name, string Value)> { ("x-checksum", "v"), ("last-seen", "v") }, sent.Trailers);
            });
        }

        [Test]
        public void RedirectHop_SameOrigin_SendsEveryTrailer([Values] HopBody body)
        {
            AssertAsync.Run(async () =>
            {
                var sent = await SendHopAsync(body, crossOrigin: false, "X-Checksum", "cookie", "X-Key");

                CollectionAssert.AreEqual(new[] { "X-Checksum, cookie, X-Key" }, sent.Announced);
                CollectionAssert.AreEqual(
                    new List<(string Name, string Value)> { ("x-checksum", "v"), ("cookie", "v"), ("x-key", "v") },
                    sent.Trailers);
            });
        }

        [Test]
        public void RedirectHop_CrossOrigin_WithNoTrailerLeft_EndsTheStreamWithData([Values] HopBody body)
        {
            AssertAsync.Run(async () =>
            {
                var sent = await SendHopAsync(body, crossOrigin: true, "Cookie", "X-Key");

                CollectionAssert.IsEmpty(sent.Announced);
                Assert.IsNull(sent.Trailers, "a DATA frame ends the stream");
            });
        }

        /// <summary>
        /// Sends the hop a 307 leads to. <c>Trailers</c> is null when a DATA frame, not a HEADERS frame, ends the
        /// stream.
        /// </summary>
        private async Task<(List<string> Announced, List<(string Name, string Value)> Trailers)> SendHopAsync(
            HopBody body, bool crossOrigin, params string[] trailers)
        {
            using var cts = new CancellationTokenSource(10000);
            using var request = CreateHopSource(body).WithRequestTrailers(trailers, () =>
            {
                var fields = new HttpHeaders();
                foreach (var name in trailers)
                    fields.Set(name, "v");
                return fields;
            });
            using var hop = RedirectInterceptor.BuildRedirectRequest(
                request,
                new Uri("https://test.example.com/hop"),
                HttpStatusCode.TemporaryRedirect,
                crossOrigin,
                new[] { "x-KEY" });

            var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
            using (conn)
            {
                var serverCodec = new Http2FrameCodec(serverStream);
                var decoder = new HpackDecoder();
                var responseTask = conn.SendRequestAsync(hop, new RequestContext(hop), cts.Token).AsTask();

                var head = await ReadHeaderBlockAsync(serverCodec, cts.Token);
                Assert.IsFalse(head.EndStream);
                var announced = decoder.Decode(head.Block, 0, head.Block.Length)
                    .Where(f => f.Name == "trailer").Select(f => f.Value).ToList();

                // Every body here is at most one DATA frame, plus an empty one when no trailers follow a stream.
                List<(string Name, string Value)> sent = null;
                var ended = false;
                if (body != HopBody.Empty)
                {
                    var data = await serverCodec.ReadFrameAsync(16384, cts.Token);
                    Assert.AreEqual(Http2FrameType.Data, data.Type);
                    Assert.AreEqual("abc", Encoding.ASCII.GetString(data.Payload, 0, data.Length));
                    ended = data.HasFlag(Http2FrameFlags.EndStream);
                }

                if (!ended && announced.Count == 0)
                {
                    var data = await serverCodec.ReadFrameAsync(16384, cts.Token);
                    Assert.AreEqual(Http2FrameType.Data, data.Type);
                    Assert.AreEqual(0, data.Length);
                    Assert.IsTrue(data.HasFlag(Http2FrameFlags.EndStream));
                }
                else if (!ended)
                {
                    var block = await ReadHeaderBlockAsync(serverCodec, cts.Token);
                    Assert.IsTrue(block.EndStream);
                    sent = decoder.Decode(block.Block, 0, block.Block.Length);
                }

                await serverCodec.WriteFrameAsync(
                    BuildResponseHeadersFrame(head.StreamId, 200, endStream: true), cts.Token);
                Assert.AreEqual(HttpStatusCode.OK, (await responseTask).StatusCode);
                return (announced, sent);
            }
        }

        private static UHttpRequest CreateHopSource(HopBody body)
        {
            var request = new UHttpRequest(HttpMethod.POST, new Uri("https://first.example.com/upload"));
            var content = Encoding.ASCII.GetBytes("abc");
            switch (body)
            {
                case HopBody.Buffered:
                    return request.WithBody(content);
                case HopBody.StreamOfUnknownLength:
                    return request.WithStreamBody(new MemoryStream(content));
                case HopBody.StreamOfKnownLength:
                    return request.WithStreamBody(new MemoryStream(content), content.Length);
                default:
                    return request;
            }
        }
    }
}
