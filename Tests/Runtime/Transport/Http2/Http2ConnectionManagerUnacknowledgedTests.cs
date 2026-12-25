using System;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #714: a caller that brings its own stream gives it up for a connection another caller published only
    /// once that peer acknowledged our SETTINGS.
    /// </summary>
    [TestFixture]
    public class Http2ConnectionManagerUnacknowledgedTests
    {
        private const string Host = "api.example.com";
        private const int Port = 443;

        // initLockDropped: a publish drops the init lock, so a caller queued on the old one and a caller on a new
        // one can both initialize; the one that loses the publish must keep its connection as well.
        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void SecondStream_IsGivenUpOnlyForAnAcknowledgedConnection(bool initLockDropped, bool peerAnswers)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                using var manager = new Http2ConnectionManager(
                    new Http2Options { PingInterval = TimeSpan.Zero },
                    new StreamingOptions());
                var waiting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                manager.WaitingForAcknowledgementForTest = () => waiting.TrySetResult(true);
                var firstDuplex = new TestDuplexStream();
                var ownDuplex = new TestDuplexStream();

                Task<Http2Connection> firstTask = null;
                Action publishFirst = () =>
                    firstTask = manager.GetOrCreateAsync(Host, Port, firstDuplex.ClientStream, cts.Token).AsTask();
                if (initLockDropped)
                {
                    manager.AfterInitializeForTest = () =>
                    {
                        manager.AfterInitializeForTest = null;
                        DropInitLocks(manager);
                        publishFirst();
                    };
                }
                else
                {
                    publishFirst();
                    await firstTask;
                }

                var ownTask = manager.GetOrCreateAsync(Host, Port, ownDuplex.ClientStream, cts.Token).AsTask();
                await Task.WhenAny(waiting.Task, ownTask, Task.Delay(Timeout.Infinite, cts.Token));
                Assert.IsFalse(ownTask.IsCompleted, "the first peer has not answered yet");
                var first = await firstTask;

                if (peerAnswers)
                {
                    await AnswerPrefaceAsync(firstDuplex.ServerStream, cts.Token);
                    Assert.AreSame(first, await ownTask);
                }
                else
                {
                    first.FailIfSettingsNotAcknowledged();
                    var own = await ownTask;
                    Assert.IsTrue(own.RunsOver(ownDuplex.ClientStream));
                    Assert.IsTrue(own.AcceptsNewStreams);
                    Assert.AreSame(own, manager.GetIfExists(Host, Port));
                }
            });
        }

        private static void DropInitLocks(Http2ConnectionManager manager)
        {
            var field = typeof(Http2ConnectionManager).GetField("_initLocks", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(field);
            ((ConcurrentDictionary<RouteKey, SemaphoreSlim>)field.GetValue(manager)).Clear();
        }

        private static async Task AnswerPrefaceAsync(Stream server, CancellationToken ct)
        {
            var preface = new byte[Http2Constants.ConnectionPreface.Length];
            int read = 0;
            while (read < preface.Length)
            {
                int n = await server.ReadAsync(preface, read, preface.Length - read, ct);
                if (n == 0)
                    throw new IOException("closed before the preface");
                read += n;
            }

            var codec = new Http2FrameCodec(server);
            await codec.ReadFrameAsync(16384, ct);
            foreach (var flags in new[] { Http2FrameFlags.None, Http2FrameFlags.Ack })
            {
                await codec.WriteFrameAsync(new Http2Frame
                {
                    Type = Http2FrameType.Settings,
                    Flags = flags,
                    StreamId = 0,
                    Payload = Array.Empty<byte>(),
                    Length = 0
                }, ct);
            }
        }
    }
}
