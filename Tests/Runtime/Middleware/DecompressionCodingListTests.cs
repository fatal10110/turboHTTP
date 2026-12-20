using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Middleware;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// #654: the Content-Encoding list is read with the shared field-list rule (RFC 9110 sections
    /// 5.6.1 and 5.6.3): OWS is SP and HTAB only and empty members are ignored, so a coding padded
    /// with U+00A0 is unknown and passes through undecoded.
    /// </summary>
    [TestFixture]
    public sealed class DecompressionCodingListTests
    {
        private static readonly byte[] Plain = Encoding.UTF8.GetBytes("coding-list-payload");

        [TestCase(", gzip ,,")]
        [TestCase("\tgzip\t")]
        [TestCase("identity,gzip")]
        public void OwsAndEmptyMembers_AreIgnored(string contentEncoding)
        {
            AssertAsync.Run(async () =>
            {
                var response = await DispatchAsync(contentEncoding, Gzip(Plain));

                Assert.AreEqual("coding-list-payload", response.GetBodyAsString());
                Assert.IsFalse(response.Headers.Contains("Content-Encoding"));
            });
        }

        [TestCase("gzip\u00A0")]
        [TestCase("\u0085gzip")]
        public void NonOwsPadding_IsAnUnknownCoding_AndPassesThrough(string contentEncoding)
        {
            AssertAsync.Run(async () =>
            {
                var wire = Gzip(Plain);

                var response = await DispatchAsync(contentEncoding, wire);

                CollectionAssert.AreEqual(wire, response.Body.ToArray());
                Assert.AreEqual(contentEncoding, response.Headers.Get("Content-Encoding"));
            });
        }

        private static async System.Threading.Tasks.Task<UHttpResponse> DispatchAsync(string contentEncoding, byte[] body)
        {
            var headers = new HttpHeaders();
            headers.Set("Content-Encoding", contentEncoding);
            var transport = new MockTransport(HttpStatusCode.OK, headers, body);
            var pipeline = new TestInterceptorPipeline(new[] { new DecompressionInterceptor() }, transport);
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/coding-list"));
            return await pipeline.ExecuteAsync(request, new RequestContext(request));
        }

        private static byte[] Gzip(byte[] input)
        {
            using var stream = new MemoryStream();
            using (var gzip = new GZipStream(stream, CompressionLevel.Fastest, leaveOpen: true))
                gzip.Write(input, 0, input.Length);

            return stream.ToArray();
        }
    }
}
