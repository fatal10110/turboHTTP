using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1120: the send methods that hand on the inner task still report every failure through the returned task, and the
    /// pooled buffer of an encoded text goes back however the send ends (checked by the base class too).
    /// </summary>
    [TestFixture]
    public sealed class WebSocketSendTaskTests : PoolLeakCheckedFixture
    {
        [Test]
        public void Client_ReportsAFailedCheckThroughTheTask()
        {
            AssertAsync.Run(async () =>
            {
                var client = new WebSocketClient();

                AssertFaulted<ArgumentNullException>(client.SendAsync((string)null));
                AssertFaulted<InvalidOperationException>(client.SendAsync("text"));
                AssertFaulted<InvalidOperationException>(client.SendAsync(new ReadOnlyMemory<byte>(new byte[1])));

                await client.DisposeAsync();
                AssertFaulted<ObjectDisposedException>(client.SendAsync("text"));
                AssertFaulted<ObjectDisposedException>(client.SendAsync(new ReadOnlyMemory<byte>(new byte[1])));
            });
        }

        [Test]
        public void Connection_ReportsInvalidTextThroughTheTask()
        {
            using var connection = new WebSocketConnection();

            AssertFaulted<ArgumentNullException>(connection.SendTextAsync((string)null, CancellationToken.None));
            // A lone high surrogate, built at run time: a string literal does not keep it in an IL2CPP player (#1906).
            var loneSurrogate = new string((char)0xD800, 1);
            AssertFaulted<ArgumentException>(connection.SendTextAsync(loneSurrogate, CancellationToken.None));
        }

        [Test]
        public void EncodedText_IsReturnedOnce_WhenTheConnectionCannotSend()
        {
            using var connection = new WebSocketConnection();
            var before = ByteArrayPool.GetDiagnostics();

            AssertFaulted<InvalidOperationException>(connection.SendTextAsync("text", CancellationToken.None));

            var after = ByteArrayPool.GetDiagnostics();
            Assert.AreEqual(1, after.RentCount - before.RentCount, "rented");
            Assert.AreEqual(1, after.ReturnCount - before.ReturnCount, "returned");
        }

        [Test]
        public void EncodedText_IsReturned_WhenTheWriteEnds([Values] bool writeFails)
        {
            AssertAsync.Run(async () =>
            {
                FailingWriteStream stream = null;
                using var peer = new InMemoryWebSocketPeer(inner => stream = new FailingWriteStream(inner));
                var connection = new WebSocketConnection();
                try
                {
                    await connection.ConnectAsync(
                        new Uri("ws://localhost/send-task"),
                        peer,
                        WebSocketReceiveBackpressureTests.CreateOptions(capacity: 4),
                        CancellationToken.None);
                    stream.FailWrites = writeFails;

                    WebSocketException failure = null;
                    try
                    {
                        await connection.SendTextAsync("text", CancellationToken.None);
                    }
                    catch (WebSocketException ex)
                    {
                        failure = ex;
                    }

                    Assert.AreEqual(writeFails ? WebSocketError.SendFailed : (WebSocketError?)null, failure?.Error);
                }
                finally
                {
                    await connection.DisposeAsync();
                }
            });
        }

        private static void AssertFaulted<TException>(Task task)
            where TException : Exception
        {
            Assert.IsTrue(task.IsFaulted, "the task carries the failure");
            Assert.IsInstanceOf<TException>(task.Exception.InnerException);
        }

        private sealed class FailingWriteStream : DelegatingClientStream
        {
            public FailingWriteStream(Stream inner)
                : base(inner)
            {
            }

            public bool FailWrites { get; set; }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                FailWrites
                    ? Task.FromException(new IOException("reset"))
                    : base.WriteAsync(buffer, offset, count, cancellationToken);
        }
    }
}
