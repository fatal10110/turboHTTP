using System;
using System.IO;
using System.Net;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// #637: StreamingOptions.DefaultStreamingReceiveBufferBytes sizes only the HTTP/1.1 drain buffer of a
    /// response body; it does not size the socket receive buffers, and HTTP/2 does not read it.
    /// </summary>
    [TestFixture]
    public class StreamingReceiveBufferDrainTests
    {
        [Test]
        public void DrainBuffer_ComesFromTheOption()
        {
            AssertAsync.Run(async () =>
            {
                var source = NewSource(new byte[0], new StreamingOptions { DefaultStreamingReceiveBufferBytes = 1234 });
                try
                {
                    Assert.AreEqual(1234, source.DrainBufferBytes);
                }
                finally
                {
                    await source.DisposeAsync();
                }
            });
        }

        [Test]
        public void DrainBuffer_DefaultsTo64KiB()
        {
            AssertAsync.Run(async () =>
            {
                var withoutOptions = NewSource(new byte[0], null);
                var withDefaults = NewSource(new byte[0], new StreamingOptions());
                try
                {
                    Assert.AreEqual(64 * 1024, withoutOptions.DrainBufferBytes);
                    Assert.AreEqual(64 * 1024, withDefaults.DrainBufferBytes);
                    Assert.AreEqual(new StreamingOptions().DefaultStreamingReceiveBufferBytes, withDefaults.DrainBufferBytes);
                }
                finally
                {
                    await withoutOptions.DisposeAsync();
                    await withDefaults.DisposeAsync();
                }
            });
        }

        [Test]
        public void Drain_WithASmallDrainBuffer_ConsumesTheWholeBody()
        {
            AssertAsync.Run(async () =>
            {
                var body = new byte[10000];
                new Random(637).NextBytes(body);
                var source = NewSource(body, new StreamingOptions { DefaultStreamingReceiveBufferBytes = 7 });
                try
                {
                    await source.DrainAsync(CancellationToken.None);
                    int read = await source.ReadAsync(new byte[16], CancellationToken.None);
                    Assert.AreEqual(0, read, "the drain read the body to its end");
                }
                finally
                {
                    await source.DisposeAsync();
                }
            });
        }

        [Test]
        public void Http2_IgnoresTheOption()
        {
            using var conn = new Http2Connection(
                Stream.Null,
                new Http2Options(),
                new StreamingOptions { DefaultStreamingReceiveBufferBytes = 1 });
            Assert.AreEqual(new StreamingOptions().DefaultHttp2PerStreamReceiveBufferBytes, conn.PerStreamReceiveBufferBytes);
        }

        private static Http11ResponseBodySource NewSource(byte[] body, StreamingOptions options)
        {
            var reader = new Http11ResponseParser.BufferedStreamReader(new MemoryStream(body));
            var head = new ParsedResponseHead(reader)
            {
                StatusCode = HttpStatusCode.OK,
                Headers = HttpHeaders.Empty,
                KeepAlive = false,
                BodyKind = Http11ResponseBodyKind.ContentLength,
                ContentLength = body.Length
            };
            return new Http11ResponseBodySource(
                head, null, null, CancellationToken.None, TimeSpan.FromSeconds(30), options);
        }
    }
}
