#if NETCOREAPP
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1120: heap bytes of one small send whose stream write is pending, as a socket write often is: every async layer
    /// it passes boxes its state machine. The write is completed on the sending thread, so that thread's counter sees
    /// the whole send. Compiled for .NET only, where the per-thread allocation counter is exact.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketSendAllocationTests
    {
        private static readonly Uri TestUri = new Uri("ws://localhost/send-allocations");

        private static readonly byte[] Payload = new byte[20];

        // .NET 8, package compiled without optimization as the engine-free harness does: 832 bytes, before #1120 1496 for
        // text and 1488 for binary. Optimized: 640, before 1184 and 1192. One more async layer exceeds the bound.
        private const int MaxBytesPerSend = 900;

        [Test]
        public void SmallSend_WithAPendingWrite_StaysWithinTheBound([Values] bool text)
        {
            RunConnected((client, stream) =>
            {
                var send = text
                    ? (Func<Task>)(() => client.SendAsync("twenty byte message!"))
                    : () => client.SendAsync(new ReadOnlyMemory<byte>(Payload));

                stream.HoldWrites();
                long bytes = ThreadAllocations.PerRun(() =>
                {
                    var pending = send();
                    if (pending.IsCompleted)
                        throw new InvalidOperationException("Test premise: the send waits for its stream write.");

                    stream.CompleteWrite();
                    if (!pending.IsCompletedSuccessfully)
                        throw new InvalidOperationException("Test premise: completing the write completes the send.");
                });

                TestContext.WriteLine($"[#1120] {(text ? "text" : "binary")} send, pending write: {bytes} heap bytes");
                Assert.LessOrEqual(bytes, MaxBytesPerSend, "heap bytes per send");
            });
        }

        internal static void RunConnected(Action<WebSocketClient, HeldWriteStream> test)
        {
            AssertAsync.Run(async () =>
            {
                HeldWriteStream stream = null;
                using var peer = new InMemoryWebSocketPeer(inner => stream = new HeldWriteStream(inner));
                var options = WebSocketReceiveBackpressureTests.CreateOptions(capacity: 4);
                options.MetricsUpdateMessageInterval = 0;
                options.MetricsUpdateInterval = TimeSpan.Zero;
                await using var client = new WebSocketClient(peer);
                await client.ConnectAsync(TestUri, options, CancellationToken.None);
                try
                {
                    test(client, stream);
                }
                finally
                {
                    client.Abort();
                }
            });
        }

        /// <summary>From <see cref="HoldWrites"/> on, a write is discarded and pends until <see cref="CompleteWrite"/>.</summary>
        internal sealed class HeldWriteStream : DelegatingClientStream
        {
            // Created up front, so the stream allocates nothing while a send is measured.
            private readonly TaskCompletionSource<bool>[] _writes = new TaskCompletionSource<bool>[1024];
            private bool _hold;
            private int _started;
            private int _completed;

            public HeldWriteStream(Stream inner)
                : base(inner)
            {
                for (int i = 0; i < _writes.Length; i++)
                    _writes[i] = new TaskCompletionSource<bool>();
            }

            public void HoldWrites() => _hold = true;

            public void CompleteWrite() => _writes[_completed++].SetResult(true);

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                _hold ? _writes[_started++].Task : base.WriteAsync(buffer, offset, count, cancellationToken);

            public override Task FlushAsync(CancellationToken cancellationToken) =>
                _hold ? Task.CompletedTask : base.FlushAsync(cancellationToken);
        }
    }
}
#endif
