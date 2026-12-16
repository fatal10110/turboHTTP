using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Tools.TlsInterop;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tools.H2Interop
{
    /// <summary>
    /// Bidirectional HTTP/2 soak against Kestrel with small socket buffers (#1343, #686). Every stream uploads a large
    /// body to <c>POST /echo</c>, which streams it back while the upload is still arriving, so the client's DATA writes
    /// (holding the connection write lock) and the WINDOW_UPDATE frames its read loop owes the server compete on one
    /// socket whose buffers hold only a few KB. Before #1344 the read loop awaited the write lock for those frames:
    /// a writer blocked on a full socket then starved the server of credit, and the 60 s send-stall timer (#197) failed
    /// the connection. Pass: every request echoes its body, no stream fails on a stall timer, no ENHANCE_YOUR_CALM.
    /// <para>
    /// Not an interop row and not in CI (run.sh <c>--only soak</c>, minutes long). The product API has no socket buffer
    /// setting and no connect hook, so the harness opens the client socket itself (SO_SNDBUF/SO_RCVBUF before connect,
    /// NoDelay as HappyEyeballsConnector sets it), runs TLS 1.2+/ALPN h2 through SslStream with the platform verifier
    /// (the per-run root via SSL_CERT_FILE, no validation callback), and hands the stream to
    /// <see cref="Http2Connection"/> as Http2ConnectionManager does. Requests go through the connection's own
    /// <c>DispatchAsync</c> with default <see cref="Http2Options"/> and <see cref="StreamingOptions"/>.
    /// </para>
    /// </summary>
    internal static class BidirectionalSoak
    {
        private const string Host = "127.0.0.1";
        private const string RowName = "soak/kestrel/bidirectional";
        private static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(30);

        private sealed class Settings
        {
            public int DurationSeconds = 300;
            public int Connections = 2;
            public int Streams = 16;
            public int BodyBytes = 4 * 1024 * 1024;
            public int SocketBufferBytes = 4096;
        }

        public static async Task<int> RunAsync(string dir, IReadOnlyList<string> options)
        {
            var settings = Parse(options);
            if (settings == null)
                return 2;

            string expectedRoots = Path.Join(dir, TestPki.RootFile);
            if (!string.Equals(Environment.GetEnvironmentVariable("SSL_CERT_FILE"), expectedRoots, StringComparison.Ordinal))
            {
                Console.WriteLine("FAIL precondition: SSL_CERT_FILE must be " + expectedRoots + " (run through Tools~/h2-interop/run.sh --only soak)");
                return 1;
            }

            var streaming = new StreamingOptions();
            await using var kestrel = await KestrelHost.StartAsync(dir, socketBufferBytes: settings.SocketBufferBytes, noDataRateLimits: true)
                .ConfigureAwait(false);
            var tally = new Tally();
            var bodies = new byte[Math.Min(8, settings.Connections * settings.Streams)][];
            for (int i = 0; i < bodies.Length; i++)
                bodies[i] = InteropRows.Pattern(settings.BodyBytes, 11 + i);

            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "{0}: {1} s, {2} connection(s) x {3} concurrent streams, {4} bytes up and down per request, socket buffers {5} bytes " +
                "requested on both sides, Http2StallTimeoutSeconds {6}, Kestrel 127.0.0.1:{7} (minimum data rates off)",
                RowName, settings.DurationSeconds, settings.Connections, settings.Streams, settings.BodyBytes,
                settings.SocketBufferBytes > 0 ? settings.SocketBufferBytes.ToString(CultureInfo.InvariantCulture) : "OS default",
                streaming.Http2StallTimeoutSeconds, kestrel.Port));

            var clock = Stopwatch.StartNew();
            var deadline = TimeSpan.FromSeconds(settings.DurationSeconds);
            // In-flight requests get two stall periods to finish after the deadline; what is still running then is hung.
            var drain = TimeSpan.FromSeconds(2.0 * streaming.Http2StallTimeoutSeconds + 30);
            using var hardStop = new CancellationTokenSource(deadline + drain);
            var slots = new Task[settings.Connections];
            for (int slot = 0; slot < slots.Length; slot++)
            {
                int s = slot;
                slots[slot] = Task.Run(() => RunSlotAsync(s, settings, kestrel.Port, bodies, clock, deadline, tally, hardStop.Token));
            }

            var all = Task.WhenAll(slots);
            long lastCompleted = 0;
            while (await Task.WhenAny(all, Task.Delay(ProgressInterval)).ConfigureAwait(false) != all)
            {
                long completed = tally.Completed;
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "  t={0,4:0}s completed {1} (+{2}), failures {3}{4}",
                    clock.Elapsed.TotalSeconds, completed, completed - lastCompleted, tally.Failures,
                    completed == lastCompleted ? "  NO PROGRESS in the last interval" : ""));
                lastCompleted = completed;
                if (clock.Elapsed > deadline + drain + ProgressInterval + ProgressInterval)
                {
                    // The hard stop cancelled every request a minute ago; a request still running ignored it.
                    Console.WriteLine("FAIL " + RowName + ": requests still running after the hard stop (they ignored cancellation)");
                    return 1;
                }
            }

            await all.ConfigureAwait(false);
            double seconds = clock.Elapsed.TotalSeconds;
            var (clientSend, clientReceive) = tally.ClientBuffers;
            var (serverSend, serverReceive) = kestrel.MaxEffectiveSocketBuffers;
            double mib = (double)tally.Completed * settings.BodyBytes / (1024 * 1024);
            var latencies = tally.Latencies();

            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "  effective socket buffers (SO_SNDBUF/SO_RCVBUF, largest seen): client {0}/{1}, server {2}/{3} over {4} accepted connection(s)",
                clientSend, clientReceive, serverSend, serverReceive, kestrel.AcceptedConnections));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "  {0} requests echoed in {1:0} s: {2:0.0} MiB up and {2:0.0} MiB down, {3:0.00} MiB/s each way; " +
                "request latency p50 {4:0.00} s, p99 {5:0.00} s, max {6:0.00} s; connections opened {7}",
                tally.Completed, seconds, mib, mib / seconds,
                Percentile(latencies, 0.50), Percentile(latencies, 0.99), latencies.Length == 0 ? 0 : latencies[latencies.Length - 1],
                tally.ConnectionsOpened));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "  send-stall {0}, response-body-stall {1}, ENHANCE_YOUR_CALM {2}, body mismatch {3}, hung {4}, other failures {5}",
                tally.SendStalls, tally.BodyStalls, tally.EnhanceYourCalm, tally.Mismatches, tally.Hung, tally.Other));
            foreach (var (message, count) in tally.Messages())
                Console.WriteLine("    " + count.ToString(CultureInfo.InvariantCulture) + " x " + message);

            bool clean = tally.Failures == 0 && tally.Completed > 0 &&
                clientSend > 0 && (settings.SocketBufferBytes == 0 || kestrel.AcceptedConnections > 0);
            Console.WriteLine((clean ? "PASS " : "FAIL ") + RowName);
            return clean ? 0 : 1;
        }

        private static async Task RunSlotAsync(
            int slot, Settings settings, int port, byte[][] bodies, Stopwatch clock, TimeSpan deadline, Tally tally,
            CancellationToken hardStop)
        {
            // A failure ends the connection's round; the slot reconnects and goes on until the deadline, so one
            // stall does not hide whether later connections stall too.
            while (clock.Elapsed < deadline && !hardStop.IsCancellationRequested)
            {
                using var round = CancellationTokenSource.CreateLinkedTokenSource(hardStop);
                try
                {
                    using var connection = await OpenAsync(port, settings.SocketBufferBytes, tally, hardStop).ConfigureAwait(false);
                    var workers = new Task[settings.Streams];
                    for (int i = 0; i < workers.Length; i++)
                    {
                        var body = bodies[(slot * settings.Streams + i) % bodies.Length];
                        workers[i] = RunWorkerAsync(connection, port, body, clock, deadline, tally, round, hardStop);
                    }

                    await Task.WhenAll(workers).ConfigureAwait(false);
                }
                catch (Exception ex) when (!hardStop.IsCancellationRequested)
                {
                    tally.Fail(ex, false);
                    // A refused or failed connect must not spin until the deadline.
                    await Task.Delay(1000, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception) when (hardStop.IsCancellationRequested)
                {
                    // Past the hard stop: hung requests are counted by the caller; keep the summary reachable.
                }
            }
        }

        private static async Task RunWorkerAsync(
            Http2Connection connection, int port, byte[] body, Stopwatch clock, TimeSpan deadline, Tally tally,
            CancellationTokenSource round, CancellationToken hardStop)
        {
            var uri = new Uri("https://" + Host + ":" + port.ToString(CultureInfo.InvariantCulture) + "/echo");
            DispatchFunc dispatch = (request, handler, context, ct) =>
            {
                // As RawSocketTransport.DispatchAsync does before it hands the request to the connection.
                handler.OnRequestStart(request, context);
                return connection.DispatchAsync(request, handler, context, ct);
            };

            while (clock.Elapsed < deadline && !round.IsCancellationRequested)
            {
                var started = clock.Elapsed;
                try
                {
                    var request = new UHttpRequest(HttpMethod.POST, uri, null, body);
                    using var response = await TransportDispatchHelper.CollectResponseAsync(dispatch, request, new RequestContext(request), round.Token)
                        .ConfigureAwait(false);
                    if ((int)response.StatusCode != 200)
                        throw new InvalidOperationException("POST /echo: status " + (int)response.StatusCode);
                    if (!SameBytes(response.Body, body))
                    {
                        tally.Mismatch(response.Body.Length, body.Length);
                        round.Cancel();
                        return;
                    }

                    tally.Complete(clock.Elapsed - started);
                }
                catch (Exception) when (hardStop.IsCancellationRequested)
                {
                    tally.HungRequest();
                    return;
                }
                catch (OperationCanceledException) when (round.IsCancellationRequested)
                {
                    // Another stream of this connection failed first and cancelled the round.
                    return;
                }
                catch (Exception ex)
                {
                    // Deliberately broad: every request failure (stall, protocol, I/O, TLS) is classified and counted.
                    tally.Fail(ex, true);
                    round.Cancel();
                    return;
                }
            }
        }

        private static async Task<Http2Connection> OpenAsync(int port, int socketBufferBytes, Tally tally, CancellationToken ct)
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            SslStream tls = null;
            Http2Connection connection = null;
            try
            {
                if (socketBufferBytes > 0)
                {
                    // Before connect: the SYN carries a window (and scale) for the small receive buffer.
                    socket.SendBufferSize = socketBufferBytes;
                    socket.ReceiveBufferSize = socketBufferBytes;
                }

                await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), ct).ConfigureAwait(false);
                tally.RecordClientBuffers(socket.SendBufferSize, socket.ReceiveBufferSize);
                tls = new SslStream(new NetworkStream(socket, ownsSocket: true), leaveInnerStreamOpen: false);
                socket = null;
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = Host,
                    ApplicationProtocols = new List<SslApplicationProtocol> { SslApplicationProtocol.Http2 },
                }, ct).ConfigureAwait(false);
                if (tls.NegotiatedApplicationProtocol != SslApplicationProtocol.Http2)
                    throw new InvalidOperationException("ALPN did not select h2 (" + tls.NegotiatedApplicationProtocol + ")");

                connection = new Http2Connection(tls, Host, port, new Http2Options(), new StreamingOptions());
                tls = null;
                await connection.InitializeAsync(ct).ConfigureAwait(false);
                tally.ConnectionOpened();
                var opened = connection;
                connection = null;
                return opened;
            }
            finally
            {
                connection?.Dispose();
                tls?.Dispose();
                socket?.Dispose();
            }
        }

        private static bool SameBytes(ReadOnlySequence<byte> actual, byte[] expected)
        {
            if (actual.Length != expected.Length)
                return false;
            int offset = 0;
            foreach (var segment in actual)
            {
                if (!segment.Span.SequenceEqual(expected.AsSpan(offset, segment.Length)))
                    return false;
                offset += segment.Length;
            }

            return true;
        }

        private static double Percentile(double[] sorted, double p) =>
            sorted.Length == 0 ? 0 : sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(p * sorted.Length) - 1)];

        private static Settings Parse(IReadOnlyList<string> options)
        {
            var settings = new Settings();
            for (int i = 0; i < options.Count; i += 2)
            {
                if (i + 1 >= options.Count || !int.TryParse(options[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out int value))
                    return Usage();
                switch (options[i])
                {
                    case "--duration": settings.DurationSeconds = value; break;
                    case "--connections": settings.Connections = value; break;
                    case "--streams": settings.Streams = value; break;
                    case "--body-bytes": settings.BodyBytes = value; break;
                    case "--socket-buffer": settings.SocketBufferBytes = value; break;
                    default: return Usage();
                }
            }

            // Streams beyond Kestrel's MaxStreamsPerConnection (100) would queue on the client, not run concurrently.
            if (settings.DurationSeconds < 1 || settings.Connections < 1 || settings.Streams < 1 || settings.Streams > 100 ||
                settings.BodyBytes < 1)
                return Usage();
            return settings;
        }

        private static Settings Usage()
        {
            Console.Error.WriteLine(
                "usage: TurboHTTP.H2Interop soak <dir> [--duration <s>] [--connections <n>] [--streams <n, 1..100>] " +
                "[--body-bytes <n>] [--socket-buffer <bytes, 0 = OS default>]");
            return null;
        }

        /// <summary>Counters shared by every worker; each is an Interlocked field or guarded by <see cref="_lock"/>.</summary>
        private sealed class Tally
        {
            private readonly object _lock = new object();
            private readonly List<double> _latencies = new List<double>();
            private readonly Dictionary<string, int> _messages = new Dictionary<string, int>(StringComparer.Ordinal);
            private long _completed;
            private int _sendStalls, _bodyStalls, _calm, _mismatches, _hung, _other, _opened;
            private int _clientSend, _clientReceive;

            public long Completed => Interlocked.Read(ref _completed);
            public int SendStalls => Volatile.Read(ref _sendStalls);
            public int BodyStalls => Volatile.Read(ref _bodyStalls);
            public int EnhanceYourCalm => Volatile.Read(ref _calm);
            public int Mismatches => Volatile.Read(ref _mismatches);
            public int Hung => Volatile.Read(ref _hung);
            public int Other => Volatile.Read(ref _other);
            public int ConnectionsOpened => Volatile.Read(ref _opened);
            public int Failures => SendStalls + BodyStalls + EnhanceYourCalm + Mismatches + Hung + Other;

            public (int Send, int Receive) ClientBuffers
            {
                get
                {
                    lock (_lock)
                        return (_clientSend, _clientReceive);
                }
            }

            public void ConnectionOpened() => Interlocked.Increment(ref _opened);

            public void RecordClientBuffers(int send, int receive)
            {
                lock (_lock)
                {
                    _clientSend = Math.Max(_clientSend, send);
                    _clientReceive = Math.Max(_clientReceive, receive);
                }
            }

            public void Complete(TimeSpan latency)
            {
                Interlocked.Increment(ref _completed);
                lock (_lock)
                    _latencies.Add(latency.TotalSeconds);
            }

            public void HungRequest()
            {
                Interlocked.Increment(ref _hung);
                Note("request still running after the deadline plus two stall periods (cancelled)");
            }

            public void Mismatch(long actual, int expected)
            {
                Interlocked.Increment(ref _mismatches);
                Note("echoed body differs (" + actual.ToString(CultureInfo.InvariantCulture) + " of " +
                    expected.ToString(CultureInfo.InvariantCulture) + " bytes)");
            }

            public void Fail(Exception ex, bool request)
            {
                string text = Describe(ex);
                // Http2Connection.Lifecycle: FailConnectionIfSendStalled ("send stalled") and CreateStallTimeoutError
                // ("response body stalled"). The client's own bounds (QueueControlFrame, the CONTINUATION limits)
                // throw Http2ProtocolException(EnhanceYourCalm) with a message that does not name the code, so the
                // exception chain is checked by type; a GOAWAY from the server names it in the text
                // ("error=EnhanceYourCalm").
                if (text.IndexOf("send stalled", StringComparison.OrdinalIgnoreCase) >= 0)
                    Interlocked.Increment(ref _sendStalls);
                else if (text.IndexOf("body stalled", StringComparison.OrdinalIgnoreCase) >= 0)
                    Interlocked.Increment(ref _bodyStalls);
                else if (IsEnhanceYourCalm(ex) ||
                    text.Replace("_", "").IndexOf("EnhanceYourCalm", StringComparison.OrdinalIgnoreCase) >= 0)
                    Interlocked.Increment(ref _calm);
                else
                    Interlocked.Increment(ref _other);
                Note((request ? "request: " : "connect: ") + text);
            }

            public double[] Latencies()
            {
                lock (_lock)
                {
                    var sorted = _latencies.ToArray();
                    Array.Sort(sorted);
                    return sorted;
                }
            }

            public IEnumerable<(string Message, int Count)> Messages()
            {
                lock (_lock)
                    return _messages.OrderByDescending(m => m.Value).Take(10).Select(m => (m.Key, m.Value)).ToArray();
            }

            private void Note(string message)
            {
                lock (_lock)
                {
                    _messages.TryGetValue(message, out int count);
                    _messages[message] = count + 1;
                }
            }

            private static bool IsEnhanceYourCalm(Exception ex)
            {
                for (var link = ex; link != null; link = link.InnerException)
                {
                    if (link is Http2ProtocolException protocol && protocol.ErrorCode == Http2ErrorCode.EnhanceYourCalm)
                        return true;
                }

                return false;
            }

            private static string Describe(Exception ex)
            {
                var text = new StringBuilder(ex.GetType().Name).Append(": ").Append(ex.Message);
                for (var inner = ex.InnerException; inner != null; inner = inner.InnerException)
                    text.Append(" <- ").Append(inner.GetType().Name).Append(": ").Append(inner.Message);
                return text.ToString();
            }
        }
    }
}
