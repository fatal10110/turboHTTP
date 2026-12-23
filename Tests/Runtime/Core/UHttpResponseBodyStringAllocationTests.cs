#if NETCOREAPP
using System;
using System.Net;
using System.Text;
using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #578: decoding a multi-segment body allocates the result string and a constant, not a copy of the body.
    /// Compiled for .NET only, where the per-thread counter is exact.
    /// </summary>
    [TestFixture]
    public class UHttpResponseBodyStringAllocationTests
    {
        private const int SegmentSize = 16 * 1024;
        private const int Rounds = 5;

        // The decoder and its fallback buffer. Far below one segment, so a per-segment copy fails too.
        private const long MaxOverheadBytes = 512;

        [TestCase(null, 64 * 1024)]
        [TestCase(null, 2 * 1024 * 1024)]
        [TestCase(null, 20 * 1024 * 1024)]
        [TestCase("utf-8", 2 * 1024 * 1024)]
        [TestCase("utf-16", 2 * 1024 * 1024)]
        [TestCase("us-ascii", 2 * 1024 * 1024)]
        [TestCase("iso-8859-1", 2 * 1024 * 1024)]
        [TestCase("windows-1252", 2 * 1024 * 1024)]
        public void MultiSegmentBody_AllocatesTheStringAndAConstant(string charset, int size)
        {
            var body = Body(charset, size);
            var headers = new HttpHeaders();
            if (charset != null)
                headers.Set("Content-Type", "text/plain; charset=" + charset);
            using var response = new UHttpResponse(
                HttpStatusCode.OK,
                headers,
                SegmentedBody.CutEvery(body, SegmentSize),
                null,
                TimeSpan.Zero,
                new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/")));
            var encoding = response.GetCharsetEncoding();

            string Decode() => charset == null ? response.GetBodyAsString() : response.GetBodyAsString(encoding);

            Assert.IsFalse(response.Body.IsSingleSegment);
            var text = Decode();
            var rounds = new AllocationRounds();
            for (var round = 0; round < Rounds; round++)
            {
                var start = GC.GetAllocatedBytesForCurrentThread();
                text = Decode();
                rounds.AddRound(GC.GetAllocatedBytesForCurrentThread() - start, 1);
            }

            Assert.IsTrue(string.Equals(encoding.GetString(body), text, StringComparison.Ordinal), "text");
            var stringBytes = StringBytes(text.Length);
            var overhead = rounds.TotalBytes - stringBytes;
            var reading = (charset ?? "default") + " " + size + " B body: " + rounds.TotalBytes + " B allocated, result string " +
                stringBytes + " B, other " + overhead + " B";
            TestContext.WriteLine("[#578][Allocation] " + reading);
            Assert.LessOrEqual(overhead, MaxOverheadBytes, reading);
        }

        private static long StringBytes(int length)
        {
            var start = GC.GetAllocatedBytesForCurrentThread();
            var text = new string('x', length);
            var bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            GC.KeepAlive(text);
            return bytes;
        }

        // UTF-8 bodies repeat a 3-byte character after one ASCII byte, so characters straddle the segment boundaries.
        private static byte[] Body(string charset, int size)
        {
            var body = new byte[size];
            if (charset != null && charset != "utf-8")
            {
                Array.Fill(body, (byte)0x41);
                return body;
            }

            body[0] = 0x41;
            var euro = Encoding.UTF8.GetBytes("\u20AC");
            for (var i = 1; i < size; i++)
                body[i] = euro[(i - 1) % 3];
            return body;
        }
    }
}
#endif
