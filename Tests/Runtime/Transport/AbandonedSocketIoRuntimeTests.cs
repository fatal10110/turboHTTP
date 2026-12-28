// The Editor always runs Mono, but defines ENABLE_IL2CPP when the Player Settings backend is IL2CPP.
#if !ENABLE_IL2CPP || UNITY_EDITOR
using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Connection;
using TurboHTTP.Transport.Http1;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// #531: the gate of <see cref="AbandonedSocketIo"/> works around an IL2CPP defect, so on every other runtime
    /// production code (no bound of its own) records no abandoned operation and never delays a new socket. An
    /// abandoned operation is still observed and its resource disposed. The gate itself is tested on every
    /// runtime by <see cref="AbandonedSocketIoTests"/>, whose calls carry a bound.
    /// </summary>
    [TestFixture]
    public class AbandonedSocketIoRuntimeTests
    {
        // Guard only: every awaited step ends long before this; it never synchronizes a test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(15);

        [SetUp]
        public void SetUp()
        {
            AssertAsync.Run(async () =>
                await AbandonedSocketIoTests.WaitUntilAsync(
                    () => AbandonedSocketIo.PendingCount == 0, "earlier abandoned operations never settled"),
                Guard);
        }

        [Test]
        public void DefaultConnector_OperationPending_ConnectsWithoutWaiting()
        {
            var operation = new TaskCompletionSource<int>();
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                AssertAsync.Run(async () =>
                {
                    // A bound of its own, so that something is pending for the connect to ignore.
                    AbandonedSocketIo.Track(operation.Task, AbandonedSocketIoTests.LongSettle);
                    Assert.AreEqual(1, AbandonedSocketIo.PendingCount);
                    Assert.IsTrue(
                        AbandonedSocketIo.WaitForSettledAsync(CancellationToken.None).IsCompletedSuccessfully,
                        "the production wait must return at once");

                    var connect = HappyEyeballsConnector.ConnectAsync(
                        new[] { IPAddress.Loopback },
                        ((IPEndPoint)listener.LocalEndpoint).Port,
                        Timeout.InfiniteTimeSpan,
                        new HappyEyeballsOptions(),
                        CancellationToken.None);

                    var waited = false;
                    await AbandonedSocketIoTests.WaitUntilAsync(
                        () => (waited |= AbandonedSocketIo.HasWaiters) || connect.IsCompleted,
                        "the connect neither waited nor completed");
                    Assert.IsFalse(waited, "the connect waited for the abandoned operation");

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
        public void AbandonOnCancel_AbandonedTask_IsNotCounted_ButItsResourceIsDisposed()
        {
            var operation = new TaskCompletionSource<int>();
            var resource = new DisposeSignal();
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource();
                var wait = AbandonOnCancel.WaitAsync(operation.Task, cts.Token, resource);
                cts.Cancel();
                await AssertCanceledAsync(wait);

                Assert.AreEqual(0, AbandonedSocketIo.PendingCount, "nothing is counted outside IL2CPP");
                Assert.IsFalse(resource.Disposed.IsCompleted, "the resource stays open until the task ended");

                operation.SetException(new IOException("socket closed"));
                await AbandonedSocketIoTests.AssertCompletesAsync(
                    resource.Disposed, "the resource was not disposed once the abandoned task ended");
            }, Guard);
        }

        [Test]
        public void HeadRead_Abandoned_IsNotCounted_ButItsStreamIsDisposed()
        {
            var stream = new AbandonedReadStream();
            RunUncountedReadTest(stream, ct => Http11ResponseParser.ParseHeadAsync(stream, HttpMethod.GET, ct).AsTask());
        }

        [Test]
        public void BodyRead_Abandoned_IsNotCounted_ButItsStreamIsDisposed()
        {
            var stream = new AbandonedReadStream();
            var reader = new BufferedStreamReader(stream);
            reader.BeginBody();
            RunUncountedReadTest(stream, ct => reader.EnsureBufferedAsync(ct).AsTask());
        }

        private static void RunUncountedReadTest(AbandonedReadStream stream, Func<CancellationToken, Task> read)
        {
            AssertAsync.Run(async () =>
            {
                long expired = AbandonedSocketIo.ExpiredCount;
                using var cts = new CancellationTokenSource();
                var pending = read(cts.Token);
                await AbandonedSocketIoTests.AssertCompletesAsync(stream.ReadPending, "the read never started");
                cts.Cancel();
                await AssertCanceledAsync(pending);

                Assert.AreEqual(0, AbandonedSocketIo.PendingCount, "nothing is counted outside IL2CPP");
                Assert.AreEqual(expired, AbandonedSocketIo.ExpiredCount, "nor counted and expired at once");

                stream.EndRead(0);
                await AbandonedSocketIoTests.WaitUntilAsync(
                    () => stream.IsDisposed, "the stream was not disposed once the abandoned read ended");
            }, Guard);
        }

        private static async Task AssertCanceledAsync(Task task)
        {
            try
            {
                await task;
            }
            catch (OperationCanceledException)
            {
                return;
            }

            Assert.Fail("the abandoned operation did not end with a cancellation");
        }

        private sealed class DisposeSignal : IDisposable
        {
            private readonly TaskCompletionSource<bool> _disposed =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task Disposed => _disposed.Task;

            public void Dispose() => _disposed.TrySetResult(true);
        }
    }
}
#endif
