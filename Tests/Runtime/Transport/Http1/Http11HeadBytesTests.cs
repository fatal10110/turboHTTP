using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// Header and trailer lines are parsed from the reader's bytes (#648, #657): the parsed fields do not
    /// depend on how the bytes arrive, and common field names are shared strings in the casing received.
    /// </summary>
    [TestFixture]
    public sealed class Http11HeadBytesTests
    {
        private static readonly string LongValue = new string('v', 5000); // longer than the 4096-byte buffer

        [TestCase(1)]
        [TestCase(2)]
        [TestCase(7)]
        [TestCase(4095)]
        [TestCase(int.MaxValue)]
        public void Fields_AreTheSameWhateverTheReadSize(int readSize)
        {
            AssertAsync.Run(async () =>
            {
                var response = await ParseAsync(
                    "\r\nHTTP/1.1 200 OK\r\n" +
                    "Transfer-Encoding: chunked\r\n" +
                    "content-type:text/plain\n" +                 // bare LF, no OWS
                    "X-Custom: \t caf\u00e9 \u0085 \t\r\n" +      // OWS trimmed, obs-text kept
                    "SET-cookie: a=1\r\n" +
                    "Set-Cookie: b=2\r\n" +
                    "X-Empty:\r\n" +
                    "X-Long: " + LongValue + "\r\n" +
                    "X-Folded: one\r\n\t two \r\n   \r\n three\r\n" +
                    "\r\n" +
                    "3\r\nabc\r\n0\r\n" +
                    "server-timing: db\r\n ;dur=1\r\n" +
                    "Content-Length: 9\r\n" +                     // prohibited trailer: dropped
                    "X-Sum: 7\n" +
                    "\r\n",
                    readSize);

                CollectionAssert.AreEqual(
                    new[]
                    {
                        "Transfer-Encoding=chunked", "content-type=text/plain", "X-Custom=caf\u00e9 \u0085",
                        "SET-cookie=a=1", "SET-cookie=b=2", "X-Empty=", "X-Long=" + LongValue,
                        "X-Folded=one two three",
                    },
                    Lines(response.Headers));
                CollectionAssert.AreEqual(new[] { "server-timing=db ;dur=1", "X-Sum=7" }, Lines(response.Trailers));
                Assert.AreEqual(3, response.Body.Length);
            });
        }

        [Test]
        public void CommonNames_AreSharedStringsInTheReceivedCasing()
        {
            AssertAsync.Run(async () =>
            {
                const string wire = "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nContent-Type: a/b\r\nvary: x\r\n\r\n" +
                                    "0\r\nServer-Timing: db\r\n\r\n";
                var first = await ParseAsync(wire, int.MaxValue);
                var second = await ParseAsync(wire, 1);

                var names = first.Headers.Names.Concat(first.Trailers.Names).ToArray();
                CollectionAssert.AreEqual(new[] { "Transfer-Encoding", "Content-Type", "vary", "Server-Timing" }, names);
                var again = second.Headers.Names.Concat(second.Trailers.Names).ToArray();
                for (int i = 0; i < names.Length; i++)
                    Assert.AreSame(names[i], again[i], names[i]);
            });
        }

        [TestCase("CONTENT-TYPE")]
        [TestCase("Content-type")]
        [TestCase("Content-Typf")]
        [TestCase("X-ontent-Type")]
        [TestCase("Dat")]
        [TestCase("Q")]
        public void OtherSpellings_AreKeptAsReceived(string name)
        {
            AssertAsync.Run(async () =>
            {
                var response = await ParseAsync("HTTP/1.1 204 No Content\r\n" + name + ": 1\r\n\r\n", int.MaxValue);

                Assert.AreEqual(name, response.Headers.Names.Single());
            });
        }

        [Test]
        public void ManyFieldsInOneRead_AreAllKept()
        {
            AssertAsync.Run(async () =>
            {
                // More fields than one buffer holds: the collection grows past its first size.
                var expected = Enumerable.Range(0, Http11ResponseParser.MaxHeaderFieldCount)
                    .Select(i => "x-field-" + i + "=" + i).ToArray();
                var response = await ParseAsync(
                    "HTTP/1.1 204 No Content\r\n" + string.Concat(expected.Select(f => f.Replace("=", ": ") + "\r\n")) + "\r\n",
                    int.MaxValue);

                CollectionAssert.AreEqual(expected, Lines(response.Headers));
            });
        }

        private static IEnumerable<string> Lines(HttpHeaders headers) =>
            headers.Select(field => field.Key + "=" + field.Value).ToArray();

        private static Task<Http11TestResponse> ParseAsync(string wire, int readSize) =>
            Http11TestResponse.ReadAsync(new ShortReadStream(EncodingHelper.Latin1.GetBytes(wire), readSize), HttpMethod.GET);

        private sealed class ShortReadStream : MemoryStream
        {
            private readonly int _readSize;

            internal ShortReadStream(byte[] wire, int readSize)
                : base(wire, writable: false)
            {
                _readSize = readSize;
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                base.ReadAsync(buffer.Slice(0, Math.Min(buffer.Length, _readSize)), cancellationToken);
        }
    }
}
