using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Http1;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// #638: a drain discards body bytes inside the reader. It rents no destination buffer, so there is nothing
    /// to copy them into, and it still consumes exactly the message (RFC 9112 Section 9.3), so the connection
    /// is reused only when nothing follows it.
    /// </summary>
    [TestFixture]
    public sealed class Http11DiscardReadTests
    {
        private const int BodyBytes = 40 * 1024;

        public enum Drain
        {
            Explicit,
            Dispose
        }

        // The pool counters below are process-wide (#1988).
        [SetUp]
        public void DrainFinalizers()
        {
            PoolLeakCheck.DrainFinalizers();
        }

        [TestCase(Drain.Explicit, false)]
        [TestCase(Drain.Explicit, true)]
        [TestCase(Drain.Dispose, false)]
        [TestCase(Drain.Dispose, true)]
        public void Drain_RentsNoDestination_ConsumesTheMessage_AndReusesTheConnection(Drain drain, bool chunked)
        {
            AssertAsync.Run(async () =>
            {
                // A chunked dispose drains at most 64 KiB / 5 decoded bytes (#641).
                int length = chunked && drain == Drain.Dispose ? 12 * 1024 : BodyBytes;
                var wire = chunked ? Chunked(length) : new byte[length];
                var stream = new ReceiveScriptStream(wire);
                using var cts = new CancellationTokenSource();
                var (source, settled) = NewSource(stream, chunked, length, null, cts.Token);

                var before = ByteArrayPool.GetDiagnostics();
                await RunAsync(source, drain, cts.Token);
                var after = ByteArrayPool.GetDiagnostics();

                TestContext.WriteLine("[#638] " + drain + " chunked=" + chunked + ": arrays rented by the drain: " +
                    (after.RentCount - before.RentCount) + ", socket reads: " + stream.RequestedLengths.Count);
                Assert.AreEqual(1, after.RentCount - before.RentCount, "only the reader's own body buffer may be rented");
                Assert.AreEqual(2, after.ReturnCount - before.ReturnCount, "the reader's two buffers, each returned once");
                Assert.AreEqual(wire.Length, stream.Delivered, "wire bytes consumed");
                Assert.IsTrue(settled.Task.IsCompleted && await settled.Task, "the drained connection was not reusable");
            });
        }

        [TestCase(1)]
        [TestCase(7)]
        [TestCase(5000)]
        [TestCase(1024 * 1024)]
        public void Drain_InReadsOfAnySize_StopsAtTheEndOfTheMessage(int readBytes)
        {
            AssertAsync.Run(async () =>
            {
                var options = new StreamingOptions { DefaultStreamingReceiveBufferBytes = readBytes };
                var trailing = Chunked(BodyBytes, "x: y\r\n");

                var complete = new ReceiveScriptStream(trailing);
                var (source, settled) = NewSource(complete, chunked: true, 0, options, CancellationToken.None);
                await source.DrainAsync(CancellationToken.None);
                Assert.AreEqual("y", (await source.GetTrailersAsync(CancellationToken.None)).Get("x"));
                Assert.AreEqual(trailing.Length, complete.Delivered);
                Assert.IsTrue(await settled.Task, "a complete message with nothing after it is reusable");

                // A byte past the message was read with it: the connection state is unknown.
                var overrun = new ReceiveScriptStream(trailing.Concat(new byte[] { (byte)'H' }).ToArray());
                (source, settled) = NewSource(overrun, chunked: true, 0, options, CancellationToken.None);
                await source.DrainAsync(CancellationToken.None);
                Assert.IsFalse(await settled.Task, "bytes after the message were discarded with it");
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Drain_OfATruncatedBody_Fails_AndClosesTheConnection(bool chunked)
        {
            AssertAsync.Run(async () =>
            {
                var wire = chunked ? Chunked(BodyBytes) : new byte[BodyBytes];
                var stream = new ReceiveScriptStream(wire.Take(wire.Length / 2).ToArray());
                var (source, settled) = NewSource(stream, chunked, BodyBytes, null, CancellationToken.None);

                var error = AssertAsync.ThrowsAsync<UHttpException>(() => source.DrainAsync(CancellationToken.None).AsTask());

                Assert.AreEqual(UHttpErrorType.NetworkError, error.HttpError.Type);
                Assert.IsFalse(await settled.Task);
            });
        }

        [Test]
        public void Dispose_OfAChunkedBody_WithAReadLeftPending_HoldsNoPooledBuffer()
        {
            AssertAsync.Run(async () =>
            {
                long activeBefore = ByteArrayPool.GetDiagnostics().ActiveCount;
                var stream = new ReceiveScriptStream(Ascii("5\r\nhello\r\n")) { PendAtEnd = true };
                var (source, settled) = NewSource(stream, chunked: true, 0, null, CancellationToken.None);

                var dispose = source.DisposeAsync();

                Assert.IsTrue(dispose.IsCompleted, "the dispose waited for the peer");
                await dispose;
                Assert.IsTrue(stream.ReadPending);
                Assert.IsFalse(await settled.Task);
                // The socket read may never end (#293): nothing the pool counts may wait for it.
                Assert.AreEqual(activeBefore, ByteArrayPool.GetDiagnostics().ActiveCount, "pooled buffers still rented");

                stream.CompleteRead();
                Assert.AreEqual(activeBefore, ByteArrayPool.GetDiagnostics().ActiveCount, "a buffer was released twice");
            });
        }

        private static async Task RunAsync(Http11ResponseBodySource source, Drain drain, CancellationToken ct)
        {
            if (drain == Drain.Explicit)
                await source.DrainAsync(ct);
            else
                await source.DisposeAsync();
        }

        private static (Http11ResponseBodySource, TaskCompletionSource<bool>) NewSource(
            Stream stream, bool chunked, int length, StreamingOptions options, CancellationToken transportToken)
        {
            var reader = new BufferedStreamReader(stream);
            reader.BeginBody();
            var head = new ParsedResponseHead(reader)
            {
                StatusCode = 200,
                Headers = HttpHeaders.Empty,
                KeepAlive = true,
                BodyKind = chunked ? Http11ResponseBodyKind.Chunked : Http11ResponseBodyKind.ContentLength,
                ContentLength = chunked ? (long?)null : length
            };
            var settled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = new Http11ResponseBodySource(
                head,
                static (state, reusable) => ((TaskCompletionSource<bool>)state).TrySetResult(reusable),
                settled,
                transportToken,
                TimeSpan.FromSeconds(30),
                options);
            head.Dispose();
            return (source, settled);
        }

        // One chunk of zero bytes, the last chunk and the trailer section.
        private static byte[] Chunked(int length, string trailers = "") =>
            Ascii(length.ToString("x") + "\r\n")
                .Concat(new byte[length])
                .Concat(Ascii("\r\n0\r\n" + trailers + "\r\n"))
                .ToArray();

        private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);
    }
}
