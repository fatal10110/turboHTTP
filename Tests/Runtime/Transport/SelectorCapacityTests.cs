using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Connection;
using TurboHTTP.Transport.Tcp;
using TurboHTTP.WebSocket;
using TurboHTTP.WebSocket.Transport;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// Measures how long a receive takes while other sockets hold a pending receive (#1294). IL2CPP's Windows
    /// I/O selector puts every registered socket into one <c>select</c> call whose sets hold 64, so a socket
    /// registered after them is expected, not yet known, to get no report until earlier ones leave.
    /// <para>
    /// Each case writes one <c>TURBOHTTP_SELECT_LIMIT</c> line per step to the test output. A receive that is not
    /// reported within <see cref="Bound"/> is the result <c>STALLED</c>, and the line then says whether the data
    /// was in the socket (<c>available</c>) and whether the receive ended once the held receives did
    /// (<c>after_release</c>), which tells the full selector from lost data. Only a runtime on which the read was
    /// measured to work fails its test for another result than <c>RECEIVED</c>.
    /// </para>
    /// </summary>
    [TestFixture]
    public class SelectorCapacityTests
    {
        // A loopback receive takes about a millisecond. Ends a stalled one as a result; synchronizes nothing.
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);

        // For the held receives to end before their sockets close (#369).
        private static readonly TimeSpan HeldBound = TimeSpan.FromSeconds(20);

        /// <summary>What reads the measured socket: the bare socket, or the stream the dialer builds for a mode.</summary>
        public enum Reader
        {
            PlainSocket,
            NetworkStream,
            Saea,
            PollSelect
        }

        // The unit job measures .NET on every PR. Mono and IL2CPP stay log-only until a run is recorded on #1294.
        // Asked of the runtime, because that job compiles with the Editor's defines.
        private static readonly bool IsDotNet =
#if ENABLE_IL2CPP && !UNITY_EDITOR
            false;
#else
            Type.GetType("Mono.Runtime") == null &&
            RuntimeInformation.FrameworkDescription.StartsWith(".NET ", StringComparison.Ordinal);
#endif

        // The names a player's defines give; the unit job's defines name neither its system nor its runtime.
        private static string Platform => IsDotNet
            ? "os=" + (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "Windows" : "Unix") + " runtime=DotNet"
            : "os=" + SaeaPlatformDetection.CurrentOs + " runtime=" + SaeaPlatformDetection.CurrentRuntime;

        [Test]
        public void Receive_RegisteredAfterHeldReceives_LogsItsTime(
            [Values(Reader.PlainSocket, Reader.NetworkStream, Reader.Saea, Reader.PollSelect)] Reader reader,
            [Values(0, 40, 100)] int held)
        {
            Report("reader=" + reader, held, results => MeasureReaderAsync(reader, held, results));
        }

        /// <summary>
        /// The production path: a WebSocket opened while the receives are held. Its upgrade response is the step
        /// <c>handshake</c> (the time covers the whole upgrade), a message for its receive loop the step <c>message</c>.
        /// </summary>
        [Test]
        public void WebSocket_OpenedAfterHeldReceives_LogsItsTime(
            [Values(SocketIoMode.NetworkStream, SocketIoMode.Saea, SocketIoMode.PollSelect)] SocketIoMode mode,
            [Values(0, 40, 100)] int held)
        {
            Report("reader=WebSocket/" + mode, held, results => MeasureWebSocketAsync(mode, held, results));
        }

        [TestCase(true, "after_release=RECEIVED")]
        [TestCase(false, "after_release=STALLED")]
        public void Measure_ReceiveTheSelectorNeverReports_EndsAsAResult(bool endsOnRelease, string expected)
        {
            // The task stands in for the receive a full selector lost.
            var lost = new TaskCompletionSource<bool>();

            var result = AssertAsync.Run(() => MeasureAsync(
                "read",
                () => lost.Task,
                () => 1,
                () =>
                {
                    if (endsOnRelease)
                        lost.SetResult(true);
                },
                TimeSpan.FromMilliseconds(50)));

            Assert.IsFalse(result.Received);
            StringAssert.Contains("result=STALLED", result.Text);
            StringAssert.Contains("available=1 " + expected, result.Text);
        }

        private static void Report(string reader, int held, Func<List<Result>, Task> measure)
        {
            var results = AssertAsync.Run(async () =>
            {
                var measured = new List<Result>();
                try
                {
                    await measure(measured).ConfigureAwait(false);
                }
                catch (SocketException e)
                {
                    // Such as a descriptor limit below the two sockets of every pair.
                    measured.Add(new Result(false, "step=setup result=NOT_MEASURED error=" + e.SocketErrorCode));
                }

                return measured;
            });

            // On the test's thread, so that the lines belong to this test.
            foreach (var result in results)
                TestContext.WriteLine($"TURBOHTTP_SELECT_LIMIT {Platform} {reader} held={held} {result.Text}");

            if (!IsDotNet)
                return;
            foreach (var result in results)
                Assert.IsTrue(result.Received, result.Text);
        }

        private static async Task MeasureReaderAsync(Reader reader, int held, List<Result> results)
        {
            using var sockets = new LoopbackSockets();
            Stream stream = null;
            Task arrival = Task.CompletedTask;
            try
            {
                sockets.HoldReceives(held);

                // Registered last, and pending before anything is sent.
                var (client, peer) = sockets.Connect();
                var buffer = new byte[1];
                if (reader == Reader.PlainSocket)
                {
                    arrival = OneByteAsync(client.ReceiveAsync(new ArraySegment<byte>(buffer), SocketFlags.None));
                }
                else
                {
                    stream = ConnectionDialer.CreateBaseStream(client, ModeOf(reader));
                    arrival = OneByteAsync(stream.ReadAsync(buffer, 0, 1, CancellationToken.None));
                }

                results.Add(await MeasureAsync(
                    "read",
                    () =>
                    {
                        peer.Send(new byte[] { 1 });
                        return arrival;
                    },
                    () => client.Available,
                    sockets.ReleaseReceives,
                    Bound).ConfigureAwait(false));
            }
            finally
            {
                await sockets.EndReceivesAsync().ConfigureAwait(false);
                await EndsWithinAsync(arrival, Bound).ConfigureAwait(false);
                stream?.Dispose();
            }
        }

        private static async Task MeasureWebSocketAsync(SocketIoMode mode, int held, List<Result> results)
        {
            using var sockets = new LoopbackSockets();
            try
            {
                sockets.HoldReceives(held);

                // Connected and answered with blocking calls: only the WebSocket's own I/O meets the selector.
                var (client, peer) = sockets.Connect();
                using var transport = new RawSocketWebSocketTransport
                {
                    SocketConnectHook = (address, port, ct) => Task.FromResult(client)
                };
                await using var webSocket = new WebSocketClient(transport);
                var options = new WebSocketConnectionOptions
                {
                    SocketIoMode = mode,
                    PingInterval = TimeSpan.Zero,
                    HandshakeTimeout = TimeSpan.FromMinutes(1), // the measurement ends the wait, not the client
                    CloseHandshakeTimeout = TimeSpan.FromSeconds(1)
                }.AllowLoopbackCleartext();
                var answer = Task.Run(() => AnswerUpgrade(peer));
                Observe(answer);

                var handshake = await MeasureAsync(
                    "handshake",
                    () => webSocket.ConnectAsync(sockets.WebSocketUri, options, CancellationToken.None),
                    () => client.Available,
                    sockets.ReleaseReceives,
                    Bound).ConfigureAwait(false);
                results.Add(handshake);

                if (handshake.Received)
                {
                    results.Add(await MeasureAsync(
                        "message",
                        () =>
                        {
                            var message = ReceiveMessageAsync(webSocket);
                            peer.Send(new byte[] { 0x81, 0x01, (byte)'x' }); // an unmasked text frame (RFC 6455 section 5.2)
                            return message;
                        },
                        () => client.Available,
                        sockets.ReleaseReceives,
                        Bound).ConfigureAwait(false));
                }

                // First, so that no operation of the WebSocket is still waiting for a place when it is aborted.
                await sockets.EndReceivesAsync().ConfigureAwait(false);
                webSocket.Abort();
            }
            finally
            {
                await sockets.EndReceivesAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Times the task <paramref name="start"/> returns. When it does not end within <paramref name="bound"/>,
        /// calls <paramref name="release"/> and waits as long again, so a lost receive ends as a result.
        /// </summary>
        private static async Task<Result> MeasureAsync(
            string step, Func<Task> start, Func<int> available, Action release, TimeSpan bound)
        {
            var clock = Stopwatch.StartNew();
            var receive = start();
            if (await EndsWithinAsync(receive, bound).ConfigureAwait(false))
            {
                return new Result(
                    receive.Status == TaskStatus.RanToCompletion,
                    FormattableString.Invariant($"step={step} result={Outcome(receive)} ms={clock.Elapsed.TotalMilliseconds:F1}"));
            }

            int arrived = available();
            clock.Restart();
            release();
            await EndsWithinAsync(receive, bound).ConfigureAwait(false);
            return new Result(
                false,
                FormattableString.Invariant(
                    $"step={step} result=STALLED bound_ms={bound.TotalMilliseconds:F0} available={arrived} after_release={Outcome(receive)} after_release_ms={clock.Elapsed.TotalMilliseconds:F1}"));
        }

        private static string Outcome(Task receive)
        {
            if (!receive.IsCompleted)
                return "STALLED";
            if (receive.Status == TaskStatus.RanToCompletion)
                return "RECEIVED";
            return "FAILED(" + (receive.Exception?.GetBaseException().GetType().Name ?? "Canceled") + ")";
        }

        private static async Task<bool> EndsWithinAsync(Task task, TimeSpan bound)
        {
            Observe(task);
            await Task.WhenAny(task, Task.Delay(bound)).ConfigureAwait(false);
            return task.IsCompleted;
        }

        private static void Observe(Task task) =>
            _ = task.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);

        private static async Task OneByteAsync(Task<int> receive)
        {
            if (await receive.ConfigureAwait(false) != 1)
                throw new EndOfStreamException("The receive ended without the byte.");
        }

        private static async Task ReceiveMessageAsync(WebSocketClient webSocket)
        {
            using var message = await webSocket.ReceiveAsync(CancellationToken.None).ConfigureAwait(false);
        }

        private static SocketIoMode ModeOf(Reader reader)
        {
            switch (reader)
            {
                case Reader.Saea: return SocketIoMode.Saea;
                case Reader.PollSelect: return SocketIoMode.PollSelect;
                default: return SocketIoMode.NetworkStream;
            }
        }

        private static void AnswerUpgrade(Socket peer)
        {
            const string keyHeader = "Sec-WebSocket-Key:";
            peer.ReceiveTimeout = 3 * (int)Bound.TotalMilliseconds; // longer than the measurement waits
            var buffer = new byte[4096];
            var request = new StringBuilder();
            while (request.ToString().IndexOf("\r\n\r\n", StringComparison.Ordinal) < 0)
            {
                int read = peer.Receive(buffer);
                if (read == 0)
                    return;
                request.Append(Encoding.ASCII.GetString(buffer, 0, read));
            }

            foreach (var line in request.ToString().Split('\n'))
            {
                if (!line.StartsWith(keyHeader, StringComparison.OrdinalIgnoreCase))
                    continue;
                peer.Send(Encoding.ASCII.GetBytes(
                    "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                    "Sec-WebSocket-Accept: " +
                    WebSocketConstants.ComputeAcceptKey(line.Substring(keyHeader.Length).Trim()) + "\r\n\r\n"));
            }
        }

        private readonly struct Result
        {
            public Result(bool received, string text)
            {
                Received = received;
                Text = text;
            }

            /// <summary>The receive ended with its data within the bound.</summary>
            public bool Received { get; }

            public string Text { get; }
        }

        /// <summary>Connected loopback pairs, some with a receive that stays pending until it is released.</summary>
        private sealed class LoopbackSockets : IDisposable
        {
            private readonly Socket _listener;
            private readonly List<Socket> _sockets = new List<Socket>();
            private readonly List<Socket> _heldPeers = new List<Socket>();
            private readonly List<Task<int>> _held = new List<Task<int>>();
            private bool _released;

            public LoopbackSockets()
            {
                _listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                _listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                _listener.Listen(1); // every connection is accepted before the next one
            }

            public Uri WebSocketUri => new Uri("ws://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndPoint).Port + "/");

            public (Socket Client, Socket Peer) Connect()
            {
                var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                _sockets.Add(client);
                client.Connect(_listener.LocalEndPoint);
                var peer = _listener.Accept();
                _sockets.Add(peer);
                return (client, peer);
            }

            public void HoldReceives(int count)
            {
                for (int i = 0; i < count; i++)
                {
                    var (client, peer) = Connect();
                    _heldPeers.Add(peer);
                    _held.Add(client.ReceiveAsync(new ArraySegment<byte>(new byte[1]), SocketFlags.None));
                }
            }

            /// <summary>Sends every held receive its byte.</summary>
            public void ReleaseReceives()
            {
                if (_released)
                    return;
                _released = true;
                foreach (var peer in _heldPeers)
                {
                    try { peer.Send(new byte[] { 1 }); } catch (SocketException) { }
                }
            }

            /// <summary>Ends the held receives before their sockets close, so no job stays in the selector (#369).</summary>
            public async Task EndReceivesAsync()
            {
                ReleaseReceives();
                await EndsWithinAsync(Task.WhenAll(_held), HeldBound).ConfigureAwait(false);
            }

            public void Dispose()
            {
                foreach (var socket in _sockets)
                    socket.Dispose();
                _listener.Dispose();
            }
        }
    }
}
