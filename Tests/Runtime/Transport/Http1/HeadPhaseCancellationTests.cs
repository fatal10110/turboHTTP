using System;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// #120: one token registration (<see cref="BufferedStreamReader.CloseOnCancel"/>) covers a whole head phase. It
    /// ends a pending read and closes the connection wherever the token fires. The stream's read ignores the token
    /// and the disposal, as on Mono and IL2CPP.
    /// </summary>
    [TestFixture]
    public sealed class HeadPhaseCancellationTests
    {
        // Guard only: cancellation must end the reads long before this; it never synchronizes the test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(15);

        [Test]
        public void Cancel_PendingHeadRead_EndsItAndClosesTheConnection()
        {
            AssertAsync.Run(async () =>
            {
                using var phase = new HeadPhase();
                var read = phase.Reader.EnsureBufferedAsync(phase.Request.Token).AsTask();
                await phase.Stream.ReadPending;

                phase.Request.Cancel();

                await AssertCancelledAsync(read, phase.Request.Token);
                Assert.IsTrue(phase.Stream.IsDisposed, "the connection is closed");
                phase.Stream.EndRead(0);
            }, Guard);
        }

        [Test]
        public void Cancel_BeforeTheRead_EndsTheReadThatStartsLater()
        {
            AssertAsync.Run(async () =>
            {
                using var phase = new HeadPhase();
                // The callback runs now, finds no read, and does not run again.
                phase.Request.Cancel();

                var read = phase.Reader.EnsureBufferedAsync(phase.Request.Token).AsTask();

                await AssertCancelledAsync(read, phase.Request.Token);
                phase.Stream.EndRead(0);
            }, Guard);
        }

        [Test]
        public void Cancel_WhileTheReadStarts_EndsIt()
        {
            AssertAsync.Run(async () =>
            {
                using var phase = new HeadPhase();
                phase.Stream.OnRead = phase.Request.Cancel;

                var read = phase.Reader.EnsureBufferedAsync(phase.Request.Token).AsTask();

                await AssertCancelledAsync(read, phase.Request.Token);
                phase.Stream.EndRead(0);
            }, Guard);
        }

        [Test]
        public void Cancel_AfterTheHeadPhase_EndsABodyReadAndLeavesTheConnectionToItsOwner()
        {
            AssertAsync.Run(async () =>
            {
                using var phase = new HeadPhase();
                phase.Reader.BeginBody();
                phase.Registration.Dispose();
                var read = phase.Reader.ReadAsync(new byte[16], phase.Request.Token).AsTask();
                await phase.Stream.ReadPending;

                phase.Request.Cancel();

                await AssertCancelledAsync(read, phase.Request.Token);
                Assert.IsFalse(phase.Stream.IsDisposed, "the head phase no longer closes the connection");
                phase.Stream.EndRead(0);
            }, Guard);
        }

        private static async Task AssertCancelledAsync(Task read, CancellationToken token)
        {
            try
            {
                await read;
            }
            catch (OperationCanceledException ex)
            {
                Assert.AreEqual(token, ex.CancellationToken);
                return;
            }

            Assert.Fail("the read must end as cancelled");
        }

        private sealed class HeadPhase : IDisposable
        {
            private readonly Socket _socket = new Socket(SocketType.Stream, ProtocolType.Tcp);

            internal HeadPhase()
            {
                var connection = new PooledConnection(_socket, Stream, "origin.test", 80, false);
                Reader = new BufferedStreamReader(Stream);
                Registration = Reader.CloseOnCancel(connection, Request.Token);
            }

            internal AbandonedReadStream Stream { get; } = new AbandonedReadStream();
            internal CancellationTokenSource Request { get; } = new CancellationTokenSource();
            internal BufferedStreamReader Reader { get; }
            internal CancellationTokenRegistration Registration { get; }

            public void Dispose()
            {
                Registration.Dispose();
                Reader.Dispose();
                Request.Dispose();
                _socket.Dispose();
            }
        }
    }
}
