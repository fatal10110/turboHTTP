using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http1;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// Regression tests for #1252: chunk-size is 1*HEXDIG (RFC 9112 7.1) and HEXDIG is
    /// case-insensitive (RFC 5234 B.1), so lowercase and uppercase hex decode to the same size.
    /// </summary>
    [TestFixture]
    public class ChunkSizeHexTests
    {
        [TestCase("a", 10L)]
        [TestCase("f", 15L)]
        [TestCase("ff", 255L)]
        [TestCase("1A", 26L)]
        [TestCase("1a", 26L)]
        [TestCase("aBcDeF", 0xABCDEFL)]
        public void ParseChunkSizeLine_DecodesHexCaseInsensitively(string sizeLine, long expected)
        {
            Assert.AreEqual(expected, Http11ResponseParser.ParseChunkSizeLine(sizeLine));
        }

        [TestCase("a", 10)]
        [TestCase("ff", 255)]
        [TestCase("1A", 26)]
        [TestCase("1a", 26)]
        public void ChunkedBody_WithHexChunkSize_ParsesExactByteCount(string sizeToken, int expectedLength)
        {
            Task.Run(async () =>
            {
                var payload = new byte[expectedLength];
                for (int i = 0; i < payload.Length; i++)
                    payload[i] = (byte)('a' + (i % 26));

                var wire = new MemoryStream();
                WriteAscii(wire, "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n" + sizeToken + "\r\n");
                wire.Write(payload, 0, payload.Length);
                WriteAscii(wire, "\r\n0\r\n\r\n");
                wire.Position = 0;

                var parsed = await Http11ResponseParser.ParseAsync(wire, HttpMethod.GET, CancellationToken.None);
                try
                {
                    var body = parsed.SegmentedBody != null
                        ? parsed.SegmentedBody.ToArray()
                        : parsed.Body.ToArray();

                    Assert.AreEqual(expectedLength, body.Length);
                    CollectionAssert.AreEqual(payload, body);
                }
                finally
                {
                    parsed.ReleaseBodyBuffers();
                }
            }).GetAwaiter().GetResult();
        }

        private static void WriteAscii(Stream stream, string text)
        {
            var bytes = Encoding.ASCII.GetBytes(text);
            stream.Write(bytes, 0, bytes.Length);
        }
    }
}
