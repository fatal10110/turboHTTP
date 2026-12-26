using System;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Transport.Tcp;
using LoopbackPair = TurboHTTP.Tests.Transport.SocketChannelLifecycleTests.LoopbackPair;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// #844: the close order and the bounds of a socket belong to the options its channel (or handle hold)
    /// was built with. Nothing a test sets for its own socket reaches another one, and an interrupted test
    /// leaves nothing behind, because no process-wide switch is left to flip.
    /// </summary>
    [TestFixture]
    public class SocketChannelOptionsTests
    {
        // Guard only: every awaited step ends long before this; it never synchronizes the test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(15);

        [Test]
        public void Default_IsThePlatformsCloseOrderAndTheProductionBounds()
        {
            var options = SocketChannelOptions.Default;

            Assert.AreEqual(!SaeaPlatformDetection.CloseAbortsPendingIo, options.ShutdownBeforeClose);
            Assert.AreEqual(TimeSpan.FromSeconds(30), options.HoldTimeout);
            Assert.AreEqual(500, options.DisposeDrainTimeoutMs);
            Assert.AreEqual(500, options.DisposeJoinTimeoutMs);
            Assert.IsNull(options.Observer, "production channels have no observer");
        }

        [Test]
        public void Saea_ChannelsWithOppositeOrders_EachCloseInTheirOwn()
        {
            AssertAsync.Run(async () =>
            {
                using var closeFirstPair = await LoopbackPair.CreateAsync();
                using var shutdownFirstPair = await LoopbackPair.CreateAsync();
                var closeFirstHooks = new SocketChannelHooks();
                var shutdownFirstHooks = new SocketChannelHooks();
                var closeFirst = new SaeaSocketChannel(closeFirstPair.Client, new SocketChannelOptions(
                    shutdownBeforeClose: false, observer: closeFirstHooks));
                var shutdownFirst = new SaeaSocketChannel(shutdownFirstPair.Client, new SocketChannelOptions(
                    shutdownBeforeClose: true, observer: shutdownFirstHooks));

                Assert.IsTrue(
                    await ClosesUnderAnOperationAsync(closeFirst, closeFirstPair.Client, closeFirstHooks),
                    "close first closes the socket at once");
                Assert.IsFalse(
                    await ClosesUnderAnOperationAsync(shutdownFirst, shutdownFirstPair.Client, shutdownFirstHooks),
                    "shutdown first keeps the descriptor while an operation is in flight");
            }, Guard);
        }

        [Test]
        public void Hold_SocketsWithOppositeOrders_EachReleaseInTheirOwn()
        {
            AssertAsync.Run(async () =>
            {
                using var closeFirstPair = await LoopbackPair.CreateAsync();
                using var shutdownFirstPair = await LoopbackPair.CreateAsync();
                var closeFirst = new SocketHandleHold(closeFirstPair.Client, new SocketChannelOptions(shutdownBeforeClose: false));
                var shutdownFirst = new SocketHandleHold(shutdownFirstPair.Client, new SocketChannelOptions(shutdownBeforeClose: true));
                var read = new TaskCompletionSource<int>();
                foreach (var hold in new[] { closeFirst, shutdownFirst })
                {
                    Assert.IsTrue(hold.EnterIo());
                    hold.ExitIo(true, read.Task, write: false);
                    hold.Close();
                }

                Assert.AreEqual(SocketHandleHold.ReleasedAtClose, closeFirst.ReleaseKind);
                Assert.AreEqual(SocketHandleHold.NotReleased, shutdownFirst.ReleaseKind);

                read.SetResult(0);
                Assert.AreEqual(SocketHandleHold.ReleasedAfterEnd, shutdownFirst.ReleaseKind);
            }, Guard);
        }

        [TestCase(typeof(SaeaSocketChannel))]
        [TestCase(typeof(PollSelectSocketChannel))]
        [TestCase(typeof(SocketHandleHold))]
        [TestCase(typeof(HoldingNetworkStream))]
        [TestCase(typeof(SocketChannelOptions))]
        public void ShippingType_HasNoStaticSwitchAndNoTestHook(Type type)
        {
            const BindingFlags declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

            CollectionAssert.IsEmpty(
                type.GetProperties(declared | BindingFlags.Static).Where(p => p.CanWrite).Select(p => p.Name),
                "a settable static changes every socket of the process");
            CollectionAssert.IsEmpty(
                type.GetFields(declared | BindingFlags.Static)
                    .Where(f => !f.IsLiteral && !f.IsInitOnly && !f.IsPrivate).Select(f => f.Name),
                "a writable static outside the type's own counters");
            CollectionAssert.IsEmpty(
                type.GetMembers(declared | BindingFlags.Static | BindingFlags.Instance)
                    .Select(m => m.Name).Where(n => n.Contains("TestHook") || n.Contains("ForTest")),
                "test scaffolding belongs behind ISocketChannelObserver");
        }

        /// <summary>
        /// Disposes the channel while a receive is in flight for it (nothing reached the OS yet, so no runtime's
        /// completion matters) and returns whether that closed the socket under the receive.
        /// </summary>
        private static async Task<bool> ClosesUnderAnOperationAsync(
            SaeaSocketChannel channel, Socket socket, SocketChannelHooks hooks)
        {
            bool closed = false;
            hooks.Activated = () =>
            {
                channel.Dispose();
                closed = IsClosed(socket);
            };

            try
            {
                await channel.ReceiveAsync(new byte[16], 0, 16, CancellationToken.None);
                Assert.Fail("the receive started under a dispose completed");
            }
            catch (ObjectDisposedException)
            {
            }

            Assert.IsTrue(channel.BuffersReleased, "the ended receive released the channel");
            Assert.IsTrue(IsClosed(socket));
            return closed;
        }

        private static bool IsClosed(Socket socket)
        {
            try
            {
                _ = socket.Available;
                return false;
            }
            catch (ObjectDisposedException)
            {
                return true;
            }
            catch (SocketException)
            {
                // The call reached the operating system: the descriptor is open.
                return false;
            }
        }
    }

    /// <summary>
    /// The tests' <see cref="ISocketChannelObserver"/>: each step runs the delegate set for it, or nothing.
    /// A test may set or clear a delegate while the channel runs.
    /// </summary>
    internal sealed class SocketChannelHooks : ISocketChannelObserver
    {
        internal Action BeforeRegister { get; set; }
        internal Action Activated { get; set; }
        internal Action<SocketError> ReceiveEnded { get; set; }
        internal Action<SocketError> ReceiveCompletionMarked { get; set; }
        internal Action BeforeReceiveCopy { get; set; }
        internal Action<SocketError> SendEnded { get; set; }
        internal Action SendResult { get; set; }
        internal Action BeforePublish { get; set; }
        internal Action ReceiveServicing { get; set; }
        internal Action ReceiveServiced { get; set; }
        internal Action ReceiveFailing { get; set; }
        internal Action SendServicing { get; set; }
        internal Action SendServiced { get; set; }
        internal Action SendFailing { get; set; }
        internal Action BeforeClose { get; set; }

        void ISocketChannelObserver.BeforeRegister() => BeforeRegister?.Invoke();
        void ISocketChannelObserver.Activated() => Activated?.Invoke();
        void ISocketChannelObserver.ReceiveEnded(SocketError error) => ReceiveEnded?.Invoke(error);
        void ISocketChannelObserver.ReceiveCompletionMarked(SocketError error) => ReceiveCompletionMarked?.Invoke(error);
        void ISocketChannelObserver.BeforeReceiveCopy() => BeforeReceiveCopy?.Invoke();
        void ISocketChannelObserver.SendEnded(SocketError error) => SendEnded?.Invoke(error);
        void ISocketChannelObserver.SendResult() => SendResult?.Invoke();
        void ISocketChannelObserver.BeforePublish() => BeforePublish?.Invoke();
        void ISocketChannelObserver.ReceiveServicing() => ReceiveServicing?.Invoke();
        void ISocketChannelObserver.ReceiveServiced() => ReceiveServiced?.Invoke();
        void ISocketChannelObserver.ReceiveFailing() => ReceiveFailing?.Invoke();
        void ISocketChannelObserver.SendServicing() => SendServicing?.Invoke();
        void ISocketChannelObserver.SendServiced() => SendServiced?.Invoke();
        void ISocketChannelObserver.SendFailing() => SendFailing?.Invoke();
        void ISocketChannelObserver.BeforeClose() => BeforeClose?.Invoke();
    }

    /// <summary>
    /// A pending SAEA receive that does not end for its channel until <see cref="Dispose"/>: whenever the OS
    /// completes it, the completion is held back on its own thread, as an operation the runtime never ends (#168).
    /// </summary>
    internal sealed class StuckReceive : IDisposable
    {
        // Guard only: Dispose lets the completion go long before it.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

        // Not disposed: a completion still held after a failed assertion must not throw on it.
        private readonly ManualResetEventSlim _mayEnd = new ManualResetEventSlim(false);

        internal StuckReceive()
        {
            Hooks.ReceiveEnded = _ => _mayEnd.Wait(Guard);
        }

        /// <summary>The observer to build the channel with.</summary>
        internal SocketChannelHooks Hooks { get; } = new SocketChannelHooks();

        internal void Start(SaeaSocketChannel channel)
        {
            var receive = channel.ReceiveAsync(new byte[16], 0, 16, CancellationToken.None).AsTask();
            Assert.IsFalse(receive.IsCompleted, "precondition: nothing was sent, the receive is pending");
            // The dispose fails its caller, which no test looks at: observe the fault.
            _ = receive.ContinueWith(
                static t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        public void Dispose() => _mayEnd.Set();
    }
}
