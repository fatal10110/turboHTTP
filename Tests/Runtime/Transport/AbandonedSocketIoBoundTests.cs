using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Connection;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// #1957: the production settle bound of <see cref="AbandonedSocketIo"/> cannot be changed, and a test
    /// reaches one entry, not the process, with its own bound.
    /// </summary>
    [TestFixture]
    public class AbandonedSocketIoBoundTests
    {
        // Guard only: every awaited step ends long before this; it never synchronizes a test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(15);

        [SetUp]
        public void SetUp()
        {
            // Operations other fixtures abandoned expire within their own bound.
            AssertAsync.Run(async () =>
                await AbandonedSocketIoTests.WaitUntilAsync(
                    () => AbandonedSocketIo.PendingCount == 0, "earlier abandoned operations never settled"),
                Guard);
        }

        [Test]
        public void ProductionBound_IsOneSecondOnIl2CppOnly_AndNothingCanSetIt()
        {
            Assert.AreEqual(TimeSpan.FromSeconds(1), AbandonedSocketIo.Il2CppSettleTimeout);
#if ENABLE_IL2CPP && !UNITY_EDITOR
            Assert.AreEqual(AbandonedSocketIo.Il2CppSettleTimeout, AbandonedSocketIo.SettleTimeout);
#else
            Assert.AreEqual(TimeSpan.Zero, AbandonedSocketIo.SettleTimeout, "only IL2CPP players have the gate (#531)");
#endif

            const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            foreach (var property in typeof(AbandonedSocketIo).GetProperties(AnyStatic))
                Assert.IsFalse(property.CanWrite, property.Name + " can be set for the whole process");
            foreach (var field in typeof(AbandonedSocketIo).GetFields(AnyStatic))
                Assert.IsTrue(field.IsPrivate || field.IsInitOnly, field.Name + " can be set for the whole process");
        }

        [Test]
        public void EntryBound_ExpiresThatEntryOnly()
        {
            var brief = new TaskCompletionSource<int>();
            var lasting = new TaskCompletionSource<int>();
            try
            {
                AssertAsync.Run(async () =>
                {
                    long expired = AbandonedSocketIo.ExpiredCount;
                    AbandonedSocketIo.Track(lasting.Task, AbandonedSocketIoTests.LongSettle);
                    AbandonedSocketIo.Track(brief.Task, TimeSpan.FromMilliseconds(50));

                    await AbandonedSocketIoTests.WaitUntilAsync(
                        () => AbandonedSocketIo.ExpiredCount > expired, "the entry with the short bound never expired");
                    Assert.AreEqual(1, AbandonedSocketIo.PendingCount, "the other entry keeps its own bound");

                    var gate = AbandonedSocketIo.WaitForSettledAsync(
                        CancellationToken.None, AbandonedSocketIoTests.LongSettle);
                    Assert.IsFalse(gate.IsCompleted, "the gate opened while an entry was pending");
                    lasting.SetResult(0);
                    await AbandonedSocketIoTests.AssertCompletesAsync(gate, "the gate stayed closed");
                }, Guard);
            }
            finally
            {
                brief.TrySetResult(0);
                lasting.TrySetResult(0);
            }
        }

        // The connect of an IL2CPP player: there the default connector passes this bound, elsewhere the test does.
        [Test]
        public void Il2CppConnect_OperationNeverEnds_ConnectsAtTheIl2CppBound()
        {
            var operation = new TaskCompletionSource<int>();
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                AssertAsync.Run(async () =>
                {
                    AbandonedSocketIo.Track(operation.Task, AbandonedSocketIoTests.LongSettle);
                    var sinceStart = Stopwatch.StartNew();
                    var connect = HappyEyeballsConnector.ConnectAsync(
                        new[] { IPAddress.Loopback },
                        ((IPEndPoint)listener.LocalEndpoint).Port,
                        Timeout.InfiniteTimeSpan,
                        new HappyEyeballsOptions(),
                        CancellationToken.None,
#if ENABLE_IL2CPP && !UNITY_EDITOR
                        connector: null);
#else
                        static (address, port, ct) => HappyEyeballsConnector.ConnectEndpointAsync(
                            address, port, AbandonedSocketIo.Il2CppSettleTimeout, ct));
#endif

                    await HoldBoundAssert.ReleasedNotBeforeTheBoundAsync(
                        sinceStart, AbandonedSocketIo.Il2CppSettleTimeout, () => connect.IsCompleted, "the IL2CPP connect");
                    using var socket = await connect;
                    Assert.IsTrue(socket.Connected);
                    Assert.AreEqual(1, AbandonedSocketIo.PendingCount, "the operation is still pending");
                }, Guard);
            }
            finally
            {
                operation.TrySetResult(0);
                listener.Stop();
            }
        }

        [Test]
        public void SettleTimeoutOf_TakesTheStreamsBound_ThroughAWrapper_ElseTheProductionBound()
        {
            var bounded = new AbandonedReadStream { SettleTimeout = AbandonedSocketIoTests.LongSettle };

            Assert.AreEqual(AbandonedSocketIoTests.LongSettle, AbandonedSocketIo.SettleTimeoutOf(bounded));
            Assert.AreEqual(
                AbandonedSocketIoTests.LongSettle, AbandonedSocketIo.SettleTimeoutOf(new ReadAheadStream(bounded)));

            Assert.AreEqual(AbandonedSocketIo.SettleTimeout, AbandonedSocketIo.SettleTimeoutOf(null));
            Assert.AreEqual(AbandonedSocketIo.SettleTimeout, AbandonedSocketIo.SettleTimeoutOf(new AbandonedReadStream()));
            Assert.AreEqual(
                AbandonedSocketIo.SettleTimeout,
                AbandonedSocketIo.SettleTimeoutOf(new ReadAheadStream(new MemoryStream())));
        }

#if NETCOREAPP
        [Test]
        public void WaitForSettled_NothingAbandoned_AllocatesNothing()
        {
            long bytes = ThreadAllocations.PerRun(
                static () => AbandonedSocketIo.WaitForSettledAsync(
                    CancellationToken.None, AbandonedSocketIo.Il2CppSettleTimeout));

            TestContext.WriteLine("[#1957][Allocation] gate with nothing abandoned=" + bytes);
            Assert.AreEqual(0, bytes);
        }
#endif
    }
}
