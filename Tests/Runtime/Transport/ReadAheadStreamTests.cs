using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// The stream that carries bytes read past a CONNECT reply to the next reader (#625).
    /// </summary>
    [TestFixture]
    public sealed class ReadAheadStreamTests
    {
        [Test]
        public void Unread_IsServedBeforeOlderUnreadBytesAndTheInnerStream([Values(1, 3, 64)] int readSize)
        {
            var stream = new ReadAheadStream(Inner("inner"));
            stream.Unread(Ascii("second-"));
            stream.Unread(Ascii("first-"));

            var text = new StringBuilder();
            var buffer = new byte[readSize];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                text.Append(Encoding.ASCII.GetString(buffer, 0, read));

            Assert.AreEqual("first-second-inner", text.ToString());
        }

        [Test]
        public void Remaining_IsTheInnerStream_OnceNothingIsUnread()
        {
            var inner = Inner("inner");
            var stream = new ReadAheadStream(inner);
            Assert.AreSame(inner, stream.Remaining);

            stream.Unread(ReadOnlySpan<byte>.Empty);
            Assert.AreSame(inner, stream.Remaining);

            stream.Unread(Ascii("ab"));
            Assert.AreSame(stream, stream.Remaining);

            Assert.AreEqual(2, stream.Read(new byte[2], 0, 2));
            Assert.AreSame(inner, stream.Remaining);
        }

        [Test]
        public void EmptyRead_WithUnreadBytes_CompletesWithoutTouchingTheInnerStream()
        {
            AssertAsync.Run(async () =>
            {
                // A zero-byte read (SslStream's "is data ready") on an idle socket would wait for more data.
                var inner = Inner("inner");
                inner.Dispose();
                var stream = new ReadAheadStream(inner);
                stream.Unread(Ascii("ab"));

                Assert.AreEqual(0, await stream.ReadAsync(Memory<byte>.Empty));
                var buffer = new byte[8];
                Assert.AreEqual(2, await stream.ReadAsync(buffer.AsMemory()));
                Assert.AreEqual("ab", Encoding.ASCII.GetString(buffer, 0, 2));
            });
        }

        [Test]
        public void Writes_GoToTheInnerStream_AndLeaveTheUnreadBytes()
        {
            AssertAsync.Run(async () =>
            {
                var inner = new MemoryStream();
                var stream = new ReadAheadStream(inner);
                stream.Unread(Ascii("ab"));

                stream.Write(Ascii("1"), 0, 1);
                await stream.WriteAsync(Ascii("2"), 0, 1, CancellationToken.None);
                await stream.WriteAsync(Ascii("3").AsMemory());
                await stream.FlushAsync(CancellationToken.None);

                Assert.AreEqual("123", Encoding.ASCII.GetString(inner.ToArray()));
                Assert.AreEqual(2, stream.Read(new byte[8], 0, 8));
            });
        }

        [Test]
        public void CancelledToken_CancelsAReadOfUnreadBytes_WithoutLosingThem()
        {
            var stream = new ReadAheadStream(Inner(string.Empty));
            stream.Unread(Ascii("ab"));
            var cancelled = new CancellationToken(canceled: true);

            AssertAsync.ThrowsInstanceOfAsync<OperationCanceledException>(
                () => stream.ReadAsync(new byte[2], 0, 2, cancelled));
            AssertAsync.ThrowsInstanceOfAsync<OperationCanceledException>(
                () => stream.ReadAsync(new byte[2].AsMemory(), cancelled).AsTask());

            Assert.AreEqual(2, stream.Read(new byte[8], 0, 8));
        }

        [Test]
        public void Dispose_DisposesTheInnerStream_AndServesNothingMore()
        {
            var inner = Inner("inner");
            var stream = new ReadAheadStream(inner);
            stream.Unread(Ascii("ab"));

            stream.Dispose();
            stream.Dispose();

            Assert.IsFalse(inner.CanRead);
            Assert.Throws<ObjectDisposedException>(() => stream.Read(new byte[2], 0, 2));
        }

        private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

        private static MemoryStream Inner(string text) => new MemoryStream(Ascii(text), writable: false);
    }
}
