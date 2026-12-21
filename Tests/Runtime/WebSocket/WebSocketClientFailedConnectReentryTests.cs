using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1648: a failed connect raises OnError and OnClosed off the stack of the ConnectAsync call, so a handler that
    /// reconnects does not nest inside the failed attempt, however synchronously the transport fails.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketClientFailedConnectReentryTests
    {
        private static readonly Uri TestUri = new Uri("ws://localhost/failed-connect-reentry");

        private const int Attempts = 2000;

        // The handler stops reconnecting at this depth, so nested raises fail the test instead of overflowing the
        // stack and ending the test process.
        private const int NestingBound = 8;

        [ThreadStatic]
        private static int t_handlerDepth;

        [ThreadStatic]
        private static bool t_insideConnectCall;

        [TestCase(true)]
        [TestCase(false)]
        public void ReconnectFromOnClosed_SynchronousConnectFailures_DoNotNest(bool withOnMessageHandler)
        {
            AssertAsync.Run(async () =>
            {
                await using var client = new WebSocketClient(new SynchronouslyFailingTransport());

                // The two raise paths: with an OnMessage handler the failed connect's cleanup raises OnClosed,
                // without one the connection's Closed transition does.
                if (withOnMessageHandler)
                    client.OnMessage += message => message.Dispose();

                var reconnects = new Reconnects(client);
                client.OnClosed += (_, __) => reconnects.OnFailure();

                await reconnects.RunAndAssertAsync().ConfigureAwait(false);
            });
        }

        [Test]
        public void ReconnectFromOnError_SynchronousConnectFailures_DoNotNest()
        {
            AssertAsync.Run(async () =>
            {
                await using var client = new WebSocketClient(new SynchronouslyFailingTransport());
                var reconnects = new Reconnects(client);
                client.OnError += _ => reconnects.OnFailure();

                await reconnects.RunAndAssertAsync().ConfigureAwait(false);
            });
        }

        [TestCase(true, false)]
        [TestCase(false, false)]
        [TestCase(true, true)]
        [TestCase(false, true)]
        public void FailedConnect_RaisesEventsOffTheCallersStackAndBeforeTheTaskCompletes(
            bool withOnMessageHandler,
            bool canceled)
        {
            AssertAsync.Run(async () =>
            {
                await using var client = new WebSocketClient(new SynchronouslyFailingTransport());
                if (withOnMessageHandler)
                    client.OnMessage += message => message.Dispose();

                var events = new ConcurrentQueue<string>();
                client.OnError += _ => events.Enqueue(t_insideConnectCall ? "error-nested" : "error");
                client.OnClosed += (_, __) => events.Enqueue(t_insideConnectCall ? "closed-nested" : "closed");

                // A context that never runs its posts stands for a blocked or paused main thread: the events and
                // the task must not wait for it.
                Task connect;
                var previousContext = SynchronizationContext.Current;
                SynchronizationContext.SetSynchronizationContext(new NeverPumpingContext());
                t_insideConnectCall = true;
                try
                {
                    connect = client.ConnectAsync(TestUri, CreateOptions(), new CancellationToken(canceled));
                }
                finally
                {
                    t_insideConnectCall = false;
                    SynchronizationContext.SetSynchronizationContext(previousContext);
                }

                var error = await CaptureAsync(connect).ConfigureAwait(false);

                Assert.IsNotNull(error, "ConnectAsync should have failed.");
                Assert.AreEqual(canceled, error is OperationCanceledException, error.ToString());
                CollectionAssert.AreEqual(new[] { "error", "closed" }, events.ToArray());
            });
        }

        [Test]
        public void ResilientClient_FailedInitialConnect_IsReportedByTheTaskAlone()
        {
            AssertAsync.Run(async () =>
            {
                var options = CreateOptions().WithReconnection(WebSocketReconnectPolicy.Default);
                await using var client = new ResilientWebSocketClient(new SynchronouslyFailingTransport(), options);
                int closed = 0;
                client.OnClosed += (_, __) => Interlocked.Increment(ref closed);

                var error = await CaptureAsync(client.ConnectAsync(TestUri, CancellationToken.None)).ConfigureAwait(false);

                Assert.IsInstanceOf<WebSocketException>(error);
                Assert.AreEqual(0, Volatile.Read(ref closed), "No session opened, so none closed.");
            });
        }

        private static WebSocketConnectionOptions CreateOptions()
        {
            return WebSocketReceiveBackpressureTests.CreateOptions(capacity: 2);
        }

        private static async Task<Exception> CaptureAsync(Task task)
        {
            try
            {
                await task.ConfigureAwait(false);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        /// <summary>Connects again from each failure's event until <see cref="Attempts"/> attempts were made.</summary>
        private sealed class Reconnects
        {
            private readonly WebSocketClient _client;
            private readonly ConcurrentQueue<Task> _connects = new ConcurrentQueue<Task>();
            private readonly TaskCompletionSource<bool> _finished =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            private int _failures;
            private int _nested;

            internal Reconnects(WebSocketClient client)
            {
                _client = client;
            }

            internal void OnFailure()
            {
                t_handlerDepth++;
                try
                {
                    if (t_handlerDepth > 1)
                        Interlocked.Increment(ref _nested);

                    if (Interlocked.Increment(ref _failures) == Attempts || t_handlerDepth >= NestingBound)
                        _finished.TrySetResult(true);
                    else
                        Connect();
                }
                finally
                {
                    t_handlerDepth--;
                }
            }

            internal async Task RunAndAssertAsync()
            {
                Connect();
                await _finished.Task.ConfigureAwait(false);

                Assert.AreEqual(0, Volatile.Read(ref _nested), "A handler ran inside another attempt's handler.");
                Assert.AreEqual(Attempts, Volatile.Read(ref _failures), "Each failed connect raises its event once.");

                // Every ConnectAsync still reports its own failure. The last handler ran after the last Connect(),
                // but the handler that made that call may not have queued its task yet.
                for (int observed = 0; observed < Attempts;)
                {
                    if (!_connects.TryDequeue(out var connect))
                    {
                        await Task.Yield();
                        continue;
                    }

                    var error = await CaptureAsync(connect).ConfigureAwait(false);
                    Assert.IsInstanceOf<WebSocketException>(error);
                    observed++;
                }

                Assert.AreEqual(Attempts, Volatile.Read(ref _failures), "A failed connect raised its event twice.");
            }

            private void Connect()
            {
                _connects.Enqueue(_client.ConnectAsync(TestUri, CreateOptions(), CancellationToken.None));
            }
        }

        private sealed class NeverPumpingContext : SynchronizationContext
        {
            public override void Post(SendOrPostCallback d, object state)
            {
            }
        }

        private sealed class SynchronouslyFailingTransport : IWebSocketTransport
        {
            public Task<Stream> ConnectAsync(Uri uri, WebSocketConnectionOptions options, CancellationToken ct)
            {
                return ct.IsCancellationRequested
                    ? Task.FromCanceled<Stream>(ct)
                    : Task.FromException<Stream>(new IOException("connect refused (test)"));
            }

            public void Dispose()
            {
            }
        }
    }
}
