#if NETCOREAPP
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Tcp;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// Bytes of one whole warm request through <see cref="UHttpClient"/> (#1956), from creating the request to
    /// disposing the response, counted on every thread that works for it, the HTTP/2 read loop included. The origin
    /// answers only once the send has suspended, so every async layer on the way to the connection is paid for in
    /// every request, and never by a race. .NET 8 only (Unity's Mono has no per-thread allocation counter), with the
    /// unoptimized shadow build, whose async state machines are classes.
    /// </summary>
    [TestFixture]
    public sealed class WarmRequestAllocationTests
    {
        // The measured value. 5,960 B before #1956, when six nested async methods waited for the response; 5,224 B while
        // every request had its own copy of the client's default metadata and the buffered collector and the response
        // held a completion source, two gate objects and a release delegate (#120).
        private const long Http2BudgetBytes = 4856;
        // The measured value. 9,040 B before #1956; 8,816 B while a pending head read was raced through a Task and the
        // first attempt had an async method of its own (#120); 7,392 B while the attempt, the exchange and the first-byte
        // wait each suspended in a frame of their own (#120); 7,032 B before the change in Core named above (#120).
        private const long Http11BudgetBytes = 6664;

        [Test]
        public void Http2_WarmRequest_StaysWithinBudget() => AssertWithinBudget(http2: true, Http2BudgetBytes);

        [Test]
        public void Http11_WarmRequest_StaysWithinBudget() => AssertWithinBudget(http2: false, Http11BudgetBytes);

        private static void AssertWithinBudget(bool http2, long budgetBytes)
        {
            AssertAsync.Run(async () =>
            {
                var rounds = new AllocationRounds();
                await WarmRequests.RunAsync(http2, warmup: 200, rounds: 7, requestsPerRound: 200, rounds);

                TestContext.WriteLine($"[#1956] {(http2 ? "h2" : "h1")} bytes per warm request: {rounds.Describe()}");
                Assert.LessOrEqual(rounds.BytesPerUnit, budgetBytes, "bytes per warm request: " + rounds.Describe());
            });
        }
    }

    /// <summary>Sends requests, one at a time, over one connection to an in-memory origin.</summary>
    internal static class WarmRequests
    {
        private const string Origin = "origin.test";
        private const string Target = "https://" + Origin + "/path";

        private static readonly string[] CommonHeaders =
        {
            "Accept", "Accept-Encoding", "Accept-Language", "Authorization", "Cache-Control", "Content-Type",
            "If-None-Match", "Origin", "User-Agent", "X-Request-Id",
        };

        internal static async Task RunAsync(
            bool http2, int warmup, int rounds, int requestsPerRound, AllocationRounds result)
        {
            // Before the connection, so the read loop it starts belongs to the flow.
            var flow = FlowAllocations.Start();
            await WithClientAsync(http2, async (client, origin) =>
            {
                await SendAsync(client, origin, warmup);
                for (int round = 0; round < rounds; round++)
                {
                    long start = flow.Read();
                    await SendAsync(client, origin, requestsPerRound);
                    result.AddRound(flow.Read() - start, requestsPerRound);
                }
            });
        }

        internal static async Task WithClientAsync(bool http2, Func<UHttpClient, HeldReplyStream, Task> body)
        {
            // A connected socket for the pool's idle check; no byte ever travels on it.
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var socket = new TcpClient();
            socket.Connect((IPEndPoint)listener.LocalEndpoint);
            using var peer = listener.AcceptTcpClient();
            listener.Stop();

            using var origin = new HeldReplyStream(http2);
            using var pool = new TcpConnectionPool(maxConnectionsPerHost: 1, tlsBackend: TlsBackend.SslStream);
            using var transport = new RawSocketTransport(pool, TlsBackend.SslStream);
            Seed(pool, socket.Client, origin, http2 ? "h2" : "http/1.1");
            // Never the proxy of the machine's environment, which would take the request off the seeded connection.
            using var client = new UHttpClient(new UHttpClientOptions
            {
                Transport = transport,
                Proxy = new ProxySettings { UseEnvironmentVariables = false },
            });
            await body(client, origin);
        }

        internal static async Task SendAsync(UHttpClient client, HeldReplyStream origin, int count)
        {
            for (int i = 0; i < count; i++)
            {
                var request = client.CreateRequest(HttpMethod.GET, Target);
                foreach (var name in CommonHeaders)
                    request.WithHeader(name, "value");

                var pending = request.SendBufferedAsync();
                if (pending.IsCompleted)
                    throw new InvalidOperationException("The request ended before the origin replied.");
                origin.Reply();
                using var response = await pending;
                if (response.StatusCode != HttpStatusCode.OK)
                    throw new InvalidOperationException("The origin answers 200, not " + (int)response.StatusCode + ".");
            }
        }

        private static void Seed(TcpConnectionPool pool, Socket socket, Stream stream, string alpn)
        {
            var key = TcpConnectionPool.BuildConnectionKey(Origin, 443, true);
            var connection = new PooledConnection(socket, stream, Origin, 443, true);
            connection.UpdateTransportBinding(
                stream,
                Origin,
                443,
                isSecure: true,
                poolKey: key,
                tlsVersion: "1.3",
                tlsProviderName: "TestTls",
                negotiatedAlpnProtocol: alpn);

            var idle = (ConcurrentDictionary<string, IdleConnectionStack>)typeof(TcpConnectionPool)
                .GetField("_idleConnections", BindingFlags.NonPublic | BindingFlags.Instance)
                .GetValue(pool);
            idle.GetOrAdd(key, _ => new IdleConnectionStack()).Push(connection);
        }
    }

    /// <summary>
    /// The client side of a connection to an origin that answers each request with an empty 200, only when
    /// <see cref="Reply"/> is called. Allocates nothing of its own per request; a write completes synchronously and a
    /// read without data completes on another thread.
    /// </summary>
    internal sealed class HeldReplyStream : Stream, IValueTaskSource<int>
    {
        private const int FrameHeaderBytes = Http2Constants.FrameHeaderSize;
        private static readonly byte[] Http11Response =
            System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n");

        // Guards every field below; a read is completed outside it.
        private readonly object _gate = new object();
        private readonly bool _http2;
        private readonly byte[] _written = new byte[16 * 1024];
        private readonly byte[] _readable = new byte[1024];
        private int _writtenCount;
        private int _readableCount;
        private bool _prefaceSeen;
        private int _requestStreamId;
        private bool _replyDue;
        private bool _disposed;
        private bool _reading;
        private Memory<byte> _readBuffer;
        private ManualResetValueTaskSourceCore<int> _read =
            new ManualResetValueTaskSourceCore<int> { RunContinuationsAsynchronously = true };

        internal HeldReplyStream(bool http2)
        {
            _http2 = http2;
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

        /// <summary>
        /// Answers the request the client has written, or the next one it writes: the first send on a connection
        /// suspends before it writes.
        /// </summary>
        internal void Reply()
        {
            int streamId;
            lock (_gate)
            {
                _replyDue = _requestStreamId == 0;
                streamId = TakeRequestLocked();
            }

            Answer(streamId);
        }

        private int TakeRequestLocked()
        {
            int streamId = _requestStreamId;
            _requestStreamId = 0;
            return streamId;
        }

        private void Answer(int streamId)
        {
            if (streamId == 0)
                return;

            if (_http2)
                SendFrame(Http2FrameType.Headers, Http2FrameFlags.EndHeaders | Http2FrameFlags.EndStream, streamId, 0x88);
            else
                Send(Http11Response);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                if (_readableCount > 0 || _disposed)
                    return new ValueTask<int>(TakeLocked(buffer));

                _read.Reset();
                _readBuffer = buffer;
                _reading = true;
                return new ValueTask<int>(this, _read.Version);
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            OnWritten(buffer.Span);
            return default;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            OnWritten(buffer.AsSpan(offset, count));
            return Task.CompletedTask;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => OnWritten(buffer.AsSpan(offset, count));
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        int IValueTaskSource<int>.GetResult(short token) => _read.GetResult(token);
        ValueTaskSourceStatus IValueTaskSource<int>.GetStatus(short token) => _read.GetStatus(token);
        void IValueTaskSource<int>.OnCompleted(
            Action<object> continuation, object state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _read.OnCompleted(continuation, state, token, flags);

        protected override void Dispose(bool disposing)
        {
            lock (_gate)
                _disposed = true;
            CompleteRead();
            base.Dispose(disposing);
        }

        private void OnWritten(ReadOnlySpan<byte> bytes)
        {
            bool sendSettings = false;
            int dueStreamId = 0;
            lock (_gate)
            {
                bytes.CopyTo(_written.AsSpan(_writtenCount));
                _writtenCount += bytes.Length;
                if (_http2)
                {
                    sendSettings = ParseFramesLocked();
                }
                else if (_written.AsSpan(0, _writtenCount).EndsWith(Http11Response.AsSpan(Http11Response.Length - 4)))
                {
                    _requestStreamId = 1;
                    _writtenCount = 0;
                }

                if (_replyDue && _requestStreamId != 0)
                {
                    _replyDue = false;
                    dueStreamId = TakeRequestLocked();
                }
            }

            if (sendSettings)
            {
                SendFrame(Http2FrameType.Settings, Http2FrameFlags.None, 0);
                SendFrame(Http2FrameType.Settings, Http2FrameFlags.Ack, 0);
            }

            Answer(dueStreamId);
        }

        // True when the client's SETTINGS arrived.
        private bool ParseFramesLocked()
        {
            bool settings = false;
            int consumed = 0;
            if (!_prefaceSeen && _writtenCount >= Http2Constants.ConnectionPreface.Length)
            {
                _prefaceSeen = true;
                consumed = Http2Constants.ConnectionPreface.Length;
            }

            while (_prefaceSeen && _writtenCount - consumed >= FrameHeaderBytes)
            {
                var frame = _written.AsSpan(consumed);
                int length = FrameHeaderBytes + (frame[0] << 16 | frame[1] << 8 | frame[2]);
                if (_writtenCount - consumed < length)
                    break;

                var type = (Http2FrameType)frame[3];
                if (type == Http2FrameType.Headers)
                    _requestStreamId = frame[5] << 24 | frame[6] << 16 | frame[7] << 8 | frame[8];
                else if (type == Http2FrameType.Settings && ((Http2FrameFlags)frame[4] & Http2FrameFlags.Ack) == 0)
                    settings = true;
                consumed += length;
            }

            _written.AsSpan(consumed, _writtenCount - consumed).CopyTo(_written);
            _writtenCount -= consumed;
            return settings;
        }

        private void SendFrame(Http2FrameType type, Http2FrameFlags flags, int streamId, byte? payload = null)
        {
            Span<byte> frame = stackalloc byte[FrameHeaderBytes + 1];
            frame.Clear();
            frame[2] = (byte)(payload.HasValue ? 1 : 0);
            frame[3] = (byte)type;
            frame[4] = (byte)flags;
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(frame.Slice(5), streamId);
            frame[FrameHeaderBytes] = payload.GetValueOrDefault();
            Send(frame.Slice(0, FrameHeaderBytes + frame[2]));
        }

        private void Send(ReadOnlySpan<byte> bytes)
        {
            lock (_gate)
            {
                bytes.CopyTo(_readable.AsSpan(_readableCount));
                _readableCount += bytes.Length;
            }

            CompleteRead();
        }

        private void CompleteRead()
        {
            int count;
            lock (_gate)
            {
                if (!_reading)
                    return;

                _reading = false;
                count = TakeLocked(_readBuffer);
                _readBuffer = default;
            }

            _read.SetResult(count);
        }

        // 0 is the end of the stream: no data, so disposed.
        private int TakeLocked(Memory<byte> buffer)
        {
            int count = Math.Min(buffer.Length, _readableCount);
            _readable.AsSpan(0, count).CopyTo(buffer.Span);
            _readable.AsSpan(count, _readableCount - count).CopyTo(_readable);
            _readableCount -= count;
            return count;
        }
    }
}
#endif
