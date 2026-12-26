using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Transport.Tcp;
using LoopbackPair = TurboHTTP.Tests.Transport.SocketChannelLifecycleTests.LoopbackPair;
using PollThreadWatch = TurboHTTP.Tests.Transport.PollSelectServiceRaceTests.PollThreadWatch;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// A dispose that fails pending operations from the caller's thread (PublishWork) must not end a
    /// queued send the poll thread is still reading: the caller would reuse or return that memory
    /// while the thread copies it out. The poll thread fails the send itself once its read ends, and
    /// the send completes exactly once (#1466).
    /// </summary>
    [TestFixture]
    public class PollSelectSendDisposeTests
    {
        // Guard only: every awaited step ends long before this; it never synchronizes the test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(15);

        [Test]
        public void ServiceSend_DisposeWhileThePollThreadReadsTheSend_NeverReadsMemoryTheCallerGotBack()
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                var hooks = new SocketChannelHooks();
                var channel = new PollSelectSocketChannel(
                    pair.Client, new SocketChannelOptions(disposeJoinTimeoutMs: 50, observer: hooks));
                using var watch = new PollThreadWatch();
                hooks.SendServicing = watch.Hold;

                // Not array-backed: the send is queued for the poll thread instead of sent inline,
                // and the poll thread reads it through GetSpan.
                using var memory = new WatchedMemory(8);
                ValueTask send = channel.SendAsync(memory.Memory, CancellationToken.None);

                bool endedWhileRead;
                try
                {
                    await watch.WaitHeldAsync();

                    // A receive published after the dispose began fails every pending operation
                    // it may fail; the send the poll thread holds is not one of them.
                    hooks.BeforePublish = channel.Dispose;
                    var receive = channel.ReceiveAsync(new byte[16], 0, 16, CancellationToken.None).AsTask();
                    await AssertEndsAsync(receive, "receive");

                    // The caller that sees its send end takes its memory back.
                    endedWhileRead = send.IsCompleted;
                    if (endedWhileRead)
                        memory.GiveBack();
                }
                finally
                {
                    watch.Release();
                }

                await AssertEndsAsync(send.AsTask(), "send");
                await watch.JoinAsync();

                Assert.IsFalse(endedWhileRead, "the dispose ended the send while the poll thread was still reading its memory");
                Assert.IsFalse(memory.ReadAfterGiveBack, "the poll thread read send memory its caller already got back");
                Assert.IsNull(watch.Escaped, "the poll thread failed completing the send: " + watch.Escaped);
            }, Guard + Guard);
        }

        // The operation ends within the guard; after a dispose that is a failure (the socket is gone).
        private static async Task AssertEndsAsync(Task operation, string name)
        {
            var finished = await Task.WhenAny(operation, Task.Delay(Guard));
            Assert.AreSame(operation, finished, "the " + name + " never ended after the dispose");
            try
            {
                await operation;
                Assert.Fail("the " + name + " succeeded after the dispose");
            }
            catch (Exception ex) when (!(ex is AssertionException))
            {
            }
        }

        /// <summary>Non-array memory that records a read made after the caller took it back.</summary>
        private sealed class WatchedMemory : MemoryManager<byte>
        {
            private readonly byte[] _buffer;
            private int _givenBack;
            private int _readAfterGiveBack;

            public WatchedMemory(int length) => _buffer = new byte[length];

            public bool ReadAfterGiveBack => Volatile.Read(ref _readAfterGiveBack) != 0;

            public void GiveBack() => Volatile.Write(ref _givenBack, 1);

            public override Span<byte> GetSpan()
            {
                if (Volatile.Read(ref _givenBack) != 0)
                    Volatile.Write(ref _readAfterGiveBack, 1);
                return _buffer;
            }

            public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();

            public override void Unpin()
            {
            }

            protected override void Dispose(bool disposing)
            {
            }
        }
    }
}
