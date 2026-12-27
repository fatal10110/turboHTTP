using System;
using System.IO;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// #637: StreamingOptions.DefaultStreamingReceiveBufferBytes bounds only the drain reads of an HTTP/1.1
    /// response body; it does not size the socket receive buffers, and HTTP/2 does not read it.
    /// </summary>
    [TestFixture]
    public class StreamingReceiveBufferDrainTests
    {
        [Test]
        public void DrainRead_ComesFromTheOption()
        {
            AssertAsync.Run(async () =>
            {
                var source = NewSource(new byte[0], new StreamingOptions { DefaultStreamingReceiveBufferBytes = 1234 });
                try
                {
                    Assert.AreEqual(1234, source.DrainReadBytes);
                }
                finally
                {
                    await source.DisposeAsync();
                }
            });
        }

        [Test]
        public void DrainRead_DefaultsTo64KiB()
        {
            AssertAsync.Run(async () =>
            {
                var withoutOptions = NewSource(new byte[0], null);
                var withDefaults = NewSource(new byte[0], new StreamingOptions());
                try
                {
                    Assert.AreEqual(64 * 1024, withoutOptions.DrainReadBytes);
                    Assert.AreEqual(64 * 1024, withDefaults.DrainReadBytes);
                    Assert.AreEqual(new StreamingOptions().DefaultStreamingReceiveBufferBytes, withDefaults.DrainReadBytes);
                }
                finally
                {
                    await withoutOptions.DisposeAsync();
                    await withDefaults.DisposeAsync();
                }
            });
        }

        [Test]
        public void Drain_InSmallReads_ConsumesTheWholeBody()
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
                new Http2Options { InitialWindowSize = 65535 }, // below the preferred capacity, so that one applies
                new StreamingOptions { DefaultStreamingReceiveBufferBytes = 1 });
            Assert.AreEqual(new StreamingOptions().DefaultHttp2PerStreamReceiveBufferBytes, conn.PerStreamReceiveBufferBytes);
        }

        private static Http11ResponseBodySource NewSource(byte[] body, StreamingOptions options)
        {
            var reader = new BufferedStreamReader(new MemoryStream(body));
            reader.BeginBody();
            var head = new ParsedResponseHead(reader)
            {
                StatusCode = 200,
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
