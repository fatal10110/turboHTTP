using System;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1652: a transport that connects, answers the handshake, sends one message and closes without ever
    /// suspending. OnMessage and OnClosed stay off the stack of the ConnectAsync call that succeeds, and follow
    /// OnConnected.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketClientSynchronousConnectTests
    {
        private static readonly Uri TestUri = new Uri("ws://localhost/synchronous-connect");
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        private const int Connects = 500;

        // The handler stops reconnecting at this depth, so nested raises fail the test instead of overflowing the
        // stack and ending the test process.
        private const int NestingBound = 8;

        [ThreadStatic]
        private static bool t_insideConnectCall;

        [ThreadStatic]
        private static int t_handlerDepth;

        [TestCase(true)]
        [TestCase(false)]
        public void ImmediateClose_EventsFollowOnConnected_OffTheConnectCallersStack(bool withOnMessageHandler)
        {
            AssertAsync.Run(async () =>
            {
                using var transport = new SynchronousTransport();
                await using var client = new WebSocketClient(transport);
                var events = new EventLog(client, withOnMessageHandler);

                // The connection closes completely while the handler still runs: nothing may overtake it.
                client.OnConnected += () =>
                {
                    events.Add(transport.StreamClosed.Wait(Timeout) ? "connected" : "connection-not-closed");
                };

                await ConnectMarkedAsync(client).ConfigureAwait(false);
                await events.WaitForClosedAsync().ConfigureAwait(false);

                CollectionAssert.AreEqual(
                    withOnMessageHandler
                        ? new[] { "connected", "message", "closed" }
                        : new[] { "connected", "closed" },
                    events.ToArray());

                if (!withOnMessageHandler)
                {
                    using var message = await client.ReceiveAsync(CancellationToken.None).ConfigureAwait(false);
                    Assert.AreEqual("m", message.Text, "The message ahead of the close stays readable.");
                }
            });
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ReconnectFromOnClosed_ConnectionsThatCloseAtOnce_DoNotNest(bool withOnMessageHandler)
        {
            AssertAsync.Run(async () =>
            {
                using var transport = new SynchronousTransport();
                await using var client = new WebSocketClient(transport);
                if (withOnMessageHandler)
                    client.OnMessage += message => message.Dispose();

                var connects = new ConcurrentQueue<Task>();
                var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                int closed = 0;
                int nested = 0;
                client.OnClosed += (_, __) =>
                {
                    t_handlerDepth++;
                    try
                    {
                        if (t_handlerDepth > 1)
                            Interlocked.Increment(ref nested);

                        if (Interlocked.Increment(ref closed) == Connects || t_handlerDepth >= NestingBound)
                            finished.TrySetResult(true);
                        else
                            connects.Enqueue(client.ConnectAsync(TestUri, CreateOptions(), CancellationToken.None));
                    }
                    finally
                    {
                        t_handlerDepth--;
                    }
                };

                await client.ConnectAsync(TestUri, CreateOptions(), CancellationToken.None).ConfigureAwait(false);
                await WebSocketReceiveBackpressureTests.WaitWithTimeout(
                        finished.Task, TimeSpan.FromSeconds(60), "The reconnects stopped after " + closed + ".")
                    .ConfigureAwait(false);

                Assert.AreEqual(0, Volatile.Read(ref nested), "OnClosed ran inside another connection's OnClosed.");
                Assert.AreEqual(Connects, Volatile.Read(ref closed), "Each connection raises OnClosed once.");
                while (connects.TryDequeue(out var connect))
                    await connect.ConfigureAwait(false);
            });
        }

        [TestCase(true)]
        [TestCase(false)]
        public void CloseAsyncBlockingInsideOnConnected_DoesNotWaitForTheHandler(bool withOnMessageHandler)
        {
            AssertAsync.Run(async () =>
            {
                using var transport = new SynchronousTransport();
                await using var client = new WebSocketClient(transport);
                var events = new EventLog(client, withOnMessageHandler);
                client.OnConnected += () =>
                {
                    events.Add(transport.StreamClosed.Wait(Timeout) ? "connected" : "connection-not-closed");
                    if (!client.CloseAsync().Wait(Timeout))
                        events.Add("close-blocked");
                };

                await ConnectMarkedAsync(client).ConfigureAwait(false);
                await events.WaitForClosedAsync().ConfigureAwait(false);

                CollectionAssert.AreEqual(new[] { "connected", "closed" }, events.ToArray());
            });
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ReconnectInsideOnConnected_ClosedConnectionRaisesOnClosedBeforeTheNextOnConnected(
            bool withOnMessageHandler)
        {
            AssertAsync.Run(async () =>
            {
                using var transport = new SynchronousTransport();
                await using var client = new WebSocketClient(transport);
                var events = new ConcurrentQueue<string>();
                var bothClosed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (withOnMessageHandler)
                    client.OnMessage += message => message.Dispose();

                int closed = 0;
                client.OnClosed += (_, __) =>
                {
                    events.Enqueue("closed");
                    if (Interlocked.Increment(ref closed) == 2)
                        bothClosed.TrySetResult(true);
                };

                Task second = null;
                client.OnConnected += () =>
                {
                    events.Enqueue("connected");
                    if (second != null)
                        return;

                    second = Task.CompletedTask;
                    if (!SpinWait.SpinUntil(() => OnClosedIsDeferred(client), Timeout))
                    {
                        events.Enqueue("connection-not-closed");
                        return;
                    }

                    second = client.ConnectAsync(TestUri, CreateOptions(), CancellationToken.None);
                };

                await ConnectMarkedAsync(client).ConfigureAwait(false);
                await second.ConfigureAwait(false);
                await WebSocketReceiveBackpressureTests.WaitWithTimeout(
                    bothClosed.Task, Timeout, "OnClosed was not raised for both connections.").ConfigureAwait(false);

                CollectionAssert.AreEqual(new[] { "connected", "closed", "connected", "closed" }, events.ToArray());
            });
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ResilientClient_SessionThatClosesAtOnce_RaisesNothingOnTheConnectCallersStack(
            bool closesInsideOnConnected)
        {
            AssertAsync.Run(async () =>
            {
                using var transport = new SynchronousTransport();
                await using var client = new ResilientWebSocketClient(transport);
                var events = new EventLog(client, withOnMessageHandler: true);
                if (closesInsideOnConnected)
                {
                    // The session ends while the handler runs, so the connect path raises the deferred OnClosed.
                    var deferred = typeof(ResilientWebSocketClient).GetField(
                        "_hasDeferredClose", BindingFlags.Instance | BindingFlags.NonPublic);
                    Assert.IsNotNull(deferred, "ResilientWebSocketClient._hasDeferredClose was renamed.");
                    client.OnConnected += () => SpinWait.SpinUntil(() => (bool)deferred.GetValue(client), Timeout);
                }

                await ConnectMarkedAsync(client).ConfigureAwait(false);
                await events.WaitForClosedAsync().ConfigureAwait(false);

                CollectionAssert.AreEqual(new[] { "message", "closed" }, events.ToArray());
            });
        }

        // The Closed transition reached the client and left OnClosed to the listener. State alone turns Closed
        // earlier, and a ConnectAsync in between replaces the connection before it can raise anything.
        private static bool OnClosedIsDeferred(WebSocketClient client)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var gate = typeof(WebSocketClient).GetField("_closedEventGate", flags)?.GetValue(client);
            var arrivals = gate?.GetType().GetField("_arrivals", flags);
            Assert.IsNotNull(arrivals, "WebSocketClient._closedEventGate or its _arrivals was renamed.");
            return (int)arrivals.GetValue(gate) == 1;
        }

        private static WebSocketConnectionOptions CreateOptions()
        {
            return WebSocketReceiveBackpressureTests.CreateOptions(capacity: 2);
        }

        private static Task ConnectMarkedAsync(IWebSocketClient client)
        {
            t_insideConnectCall = true;
            try
            {
                return client.ConnectAsync(TestUri, CreateOptions(), CancellationToken.None);
            }
            finally
            {
                t_insideConnectCall = false;
            }
        }

        private sealed class EventLog
        {
            private readonly ConcurrentQueue<string> _events = new ConcurrentQueue<string>();
            private readonly TaskCompletionSource<bool> _closed =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            internal EventLog(IWebSocketClient client, bool withOnMessageHandler)
            {
                if (withOnMessageHandler)
                {
                    client.OnMessage += message =>
                    {
                        message.Dispose();
                        Add(t_insideConnectCall ? "message-nested" : "message");
                    };
                }

                client.OnClosed += (_, __) =>
                {
                    Add(t_insideConnectCall ? "closed-nested" : "closed");
                    _closed.TrySetResult(true);
                };
            }

            internal void Add(string name) => _events.Enqueue(name);

            internal string[] ToArray() => _events.ToArray();

            internal Task WaitForClosedAsync()
            {
                return WebSocketReceiveBackpressureTests.WaitWithTimeout(_closed.Task, Timeout, "OnClosed was not raised.");
            }
        }

        private sealed class SynchronousTransport : IWebSocketTransport
        {
            /// <summary>Set once a connection's stream was disposed: its receive loop saw the close.</summary>
            internal ManualResetEventSlim StreamClosed { get; } = new ManualResetEventSlim(false);

            public Task<Stream> ConnectAsync(Uri uri, WebSocketConnectionOptions options, CancellationToken ct)
            {
                return Task.FromResult<Stream>(new ImmediatelyClosingStream(StreamClosed));
            }

            public void Dispose()
            {
            }
        }

        /// <summary>
        /// Answers the upgrade request with the 101, a text message, a Close frame and EOF. Every operation
        /// completes synchronously.
        /// </summary>
        private sealed class ImmediatelyClosingStream : Stream
        {
            private static readonly Regex KeyPattern = new Regex("Sec-WebSocket-Key: *([^\\r\\n]+)\\r\\n");

            // Unmasked server frames: text "m", then Close 1000.
            private static readonly byte[] Frames = { 0x81, 0x01, (byte)'m', 0x88, 0x02, 0x03, 0xE8 };

            private readonly ManualResetEventSlim _disposed;
            private readonly MemoryStream _request = new MemoryStream();
            private readonly object _gate = new object();
            private byte[] _response;
            private int _offset;

            internal ImmediatelyClosingStream(ManualResetEventSlim disposed)
            {
                _disposed = disposed;
            }

            public override bool CanRead => true;
            public override bool CanWrite => true;
            public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                lock (_gate)
                {
                    if (_response == null)
                        return 0;

                    int n = Math.Min(count, _response.Length - _offset);
                    Buffer.BlockCopy(_response, _offset, buffer, offset, n);
                    _offset += n;
                    return n;
                }
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                return Task.FromResult(Read(buffer, offset, count));
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                lock (_gate)
                {
                    if (_response != null)
                        return;

                    _request.Write(buffer, offset, count);
                    var text = Encoding.ASCII.GetString(_request.ToArray());
                    if (!text.Contains("\r\n\r\n"))
                        return;

                    var head = Encoding.ASCII.GetBytes(
                        "HTTP/1.1 101 Switching Protocols\r\n" +
                        "Upgrade: websocket\r\n" +
                        "Connection: Upgrade\r\n" +
                        "Sec-WebSocket-Accept: " +
                        WebSocketConstants.ComputeAcceptKey(KeyPattern.Match(text).Groups[1].Value) + "\r\n\r\n");
                    var response = new byte[head.Length + Frames.Length];
                    Buffer.BlockCopy(head, 0, response, 0, head.Length);
                    Buffer.BlockCopy(Frames, 0, response, head.Length, Frames.Length);
                    _response = response;
                }
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                Write(buffer, offset, count);
                return Task.CompletedTask;
            }

            public override void Flush()
            {
            }

            public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                _disposed.Set();
                base.Dispose(disposing);
            }
        }
    }
}
