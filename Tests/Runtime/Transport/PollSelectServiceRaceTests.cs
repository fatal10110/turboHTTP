using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Transport.Tcp;
using LoopbackPair = TurboHTTP.Tests.Transport.SocketChannelLifecycleTests.LoopbackPair;
using NonArrayMemory = TurboHTTP.Tests.Transport.StreamReadIntoSmallMemoryTests.NonArrayMemory;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// An operation published after a dispose began fails every pending one from the caller's thread
    /// (PublishWork). The operation the poll thread is servicing must still complete only once (#839),
    /// and a receive must not complete at all while that thread can write its target (#838).
    /// </summary>
    [TestFixture]
    public class PollSelectServiceRaceTests
    {
        // Guard only: every awaited step ends long before this; it never synchronizes the test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(15);

        [Test]
        public void ServiceRecv_DisposeFailsPendingOperationsMeanwhile_CompletesOnceWithTheBytesRead()
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                var hooks = new SocketChannelHooks();
                var channel = new PollSelectSocketChannel(
                    pair.Client, new SocketChannelOptions(disposeJoinTimeoutMs: 50, observer: hooks));
                using var watch = new PollThreadWatch();
                hooks.ReceiveServiced = watch.Hold;

                var target = new byte[16];
                var receive = channel.ReceiveAsync(target, 0, target.Length, CancellationToken.None).AsTask();
                pair.Server.Send(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });

                try
                {
                    await watch.WaitHeldAsync();

                    // A send that passed its checks before the dispose publishes after it, and its
                    // publish fails every pending operation.
                    hooks.BeforePublish = channel.Dispose;
                    using var data = new NonArrayMemory(8);
                    var send = channel.SendAsync(data.Memory, CancellationToken.None).AsTask();

                    await AssertCanceledAsync(send, "send");
                    Assert.IsFalse(receive.IsCompleted, "a receive the poll thread is servicing was completed by another thread");
                }
                finally
                {
                    watch.Release();
                }

                await watch.JoinAsync();
                Assert.IsNull(watch.Escaped, "the poll thread failed completing the receive a second time: " + watch.Escaped);
                Assert.AreEqual(8, await receive, "the bytes read before the dispose are delivered");
                CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 0, 0, 0, 0, 0, 0, 0, 0 }, target);
            }, Guard + Guard);
        }

        [Test]
        public void ServiceSend_SendFailedByADisposeMeanwhile_CompletesOnce()
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                var hooks = new SocketChannelHooks();
                var channel = new PollSelectSocketChannel(
                    pair.Client, new SocketChannelOptions(disposeJoinTimeoutMs: 50, observer: hooks));
                using var watch = new PollThreadWatch();
                hooks.SendServiced = watch.Hold;

                // Not array-backed: the send is queued for the poll thread instead of sent inline.
                using var data = new NonArrayMemory(8);
                var send = channel.SendAsync(data.Memory, CancellationToken.None).AsTask();

                try
                {
                    await watch.WaitHeldAsync();

                    // A receive published after the dispose began fails every pending operation.
                    hooks.BeforePublish = channel.Dispose;
                    var receive = channel.ReceiveAsync(new byte[16], 0, 16, CancellationToken.None).AsTask();

                    await AssertCanceledAsync(receive, "receive");
                    await AssertCanceledAsync(send, "send");
                }
                finally
                {
                    watch.Release();
                }

                await watch.JoinAsync();
                Assert.IsNull(watch.Escaped, "the poll thread failed completing the send a second time: " + watch.Escaped);
            }, Guard + Guard);
        }

        private static async Task AssertCanceledAsync(Task operation, string name)
        {
            var finished = await Task.WhenAny(operation, Task.Delay(Guard));
            Assert.AreSame(operation, finished, "the " + name + " was not failed by the dispose");
            try
            {
                await operation;
                Assert.Fail("the " + name + " completed after the dispose failed it");
            }
            catch (OperationCanceledException)
            {
            }
        }

        /// <summary>
        /// Holds the poll thread in a hook, then records any exception that escapes it as it ends.
        /// </summary>
        internal sealed class PollThreadWatch : IDisposable
        {
            private readonly ManualResetEventSlim _held = new ManualResetEventSlim(false);
            private readonly ManualResetEventSlim _release = new ManualResetEventSlim(false);
            private Thread _pollThread;
            private Exception _escaped;

            public PollThreadWatch() => AppDomain.CurrentDomain.UnhandledException += OnUnhandled;

            public Exception Escaped => Volatile.Read(ref _escaped);

            public void Hold()
            {
                Volatile.Write(ref _pollThread, Thread.CurrentThread);
                _held.Set();
                _release.Wait(Guard);
            }

            public async Task WaitHeldAsync() =>
                Assert.IsTrue(await Task.Run(() => _held.Wait(Guard)), "the poll thread never serviced the operation");

            public void Release() => _release.Set();

            // The thread ends after the dispose: its unhandled-exception handlers have run by then.
            public async Task JoinAsync() =>
                Assert.IsTrue(await Task.Run(() => Volatile.Read(ref _pollThread).Join(Guard)), "the poll thread never ended");

            public void Dispose()
            {
                AppDomain.CurrentDomain.UnhandledException -= OnUnhandled;
                _release.Set();
                _held.Dispose();
                _release.Dispose();
            }

            private void OnUnhandled(object sender, UnhandledExceptionEventArgs e)
            {
                if (Thread.CurrentThread == Volatile.Read(ref _pollThread))
                    Volatile.Write(ref _escaped, e.ExceptionObject as Exception);
            }
        }
    }
}
