using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    // Write-side hygiene of Http2Connection: peer SETTINGS increases wait for their ACK (#704), no
    // continuation resumes on the caller's SynchronizationContext (#708, #721), Dispose never waits for a
    // GOAWAY write (#693), and the HPACK encoder buffer is released only by a write-lock holder (#692).
    public partial class Http2ConnectionTests
    {
        private const int SettingBytes = 6;

        [Test]
        public void SettingsIncrease_SenderQueuedOnWriteLock_UsesOldValuesUntilAck()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, gate) = await CreateGatedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);
                // The client has read the server's SETTINGS and SETTINGS ACK (two empty frames).
                long clientBytesRead = 2 * FrameHeaderBytes;

                // RFC 7541 Section 4.2: a lowered table size applies at once and is signalled in the next
                // block, so raising it again below is an increase.
                await WriteSettingsAndReadAckAsync(
                    serverCodec, BuildSettingsPayload(Http2SettingId.HeaderTableSize, 0), cts.Token);
                clientBytesRead += FrameHeaderBytes + SettingBytes;
                var lowered = SendGetAsync(conn, "/lowered", cts.Token);
                var loweredHeaders = await ReadHeaderBlockAsync(serverCodec, cts.Token);
                Assert.AreEqual(0x20, loweredHeaders.Block[0], "the first block signals the table size 0");
                clientBytesRead += await RespondOkAsync(serverCodec, loweredHeaders.StreamId, cts.Token);
                Assert.AreEqual(HttpStatusCode.OK, (await lowered).StatusCode);

                // Hold the write lock as a writer whose hold spans the peer's SETTINGS frame: its ACK is
                // queued behind this hold.
                var writeLock = GetWriteLock(conn);
                await writeLock.WaitAsync(cts.Token);
                var raise = BuildSettingsPayload(Http2SettingId.MaxFrameSize, 32768)
                    .Concat(BuildSettingsPayload(Http2SettingId.HeaderTableSize, 4096))
                    .ToArray();
                var processed = gate.WaitForReadStartedAfter(clientBytesRead += FrameHeaderBytes + raise.Length);
                await serverCodec.WriteFrameAsync(BuildSettingsFrame(raise), cts.Token);
                await WithWatchdog(processed, cts.Token);

                // A request whose header block (about 19 KB) fits a 32 KiB frame but not a 16 KiB one.
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/large"))
                    .WithHeader("x-large", new string('a', 30000));
                var large = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                writeLock.Release();

                // RFC 9113 Section 6.5.3: nothing built with the raised values precedes the ACK.
                var beforeAck = new List<Http2Frame>();
                while (true)
                {
                    var frame = await serverCodec.ReadFrameAsync(65536, cts.Token);
                    if (frame.Type == Http2FrameType.Settings && frame.HasFlag(Http2FrameFlags.Ack))
                        break;
                    beforeAck.Add(frame);
                }

                Assert.AreEqual(Http2FrameType.Headers, beforeAck[0].Type, "the queued request's HEADERS precede the ACK");
                foreach (var frame in beforeAck)
                {
                    Assert.LessOrEqual(frame.Length, 16384,
                        frame.Type + " frame uses the raised MAX_FRAME_SIZE before the SETTINGS ACK");
                }

                Assert.AreNotEqual(0x20, beforeAck[0].Payload[0] & 0xE0,
                    "the header block signals the raised table size before the SETTINGS ACK");
                await RespondOkAsync(serverCodec, beforeAck[0].StreamId, cts.Token);
                Assert.AreEqual(HttpStatusCode.OK, (await large).StatusCode);

                // After the ACK the raised table size is signalled (RFC 7541 Section 4.2).
                var after = SendGetAsync(conn, "/after", cts.Token);
                var afterHeaders = await ReadHeaderBlockAsync(serverCodec, cts.Token);
                Assert.AreEqual(0x20, afterHeaders.Block[0] & 0xE0, "the block after the ACK signals the new size");
                await RespondOkAsync(serverCodec, afterHeaders.StreamId, cts.Token);
                Assert.AreEqual(HttpStatusCode.OK, (await after).StatusCode);

                conn.Dispose();
            });
        }

        [Test]
        public void SettingsInitialWindowIncrease_UploadWaitingForWindow_SendsNoDataBeforeAck()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, gate) = await CreateGatedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);
                long clientBytesRead = 2 * FrameHeaderBytes;

                // Every new stream starts with a zero send window.
                await WriteSettingsAndReadAckAsync(
                    serverCodec, BuildSettingsPayload(Http2SettingId.InitialWindowSize, 0), cts.Token);
                clientBytesRead += FrameHeaderBytes + SettingBytes;

                var body = Enumerable.Repeat((byte)'u', 1000).ToArray();
                var request = new UHttpRequest(HttpMethod.POST, new Uri("https://test.example.com/upload"))
                    .WithBody(body);
                var upload = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                var headers = await ReadHeaderBlockAsync(serverCodec, cts.Token);

                // The upload waits for send window on the connection's broadcast signal.
                var signalField = typeof(Http2Connection).GetField(
                    "_sendWindowSignal", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNotNull(signalField);
                await WaitUntilAsync(() => signalField.GetValue(conn) != null, cts.Token);
                var windowSignal = (TaskCompletionSource<bool>)signalField.GetValue(conn);

                var writeLock = GetWriteLock(conn);
                await writeLock.WaitAsync(cts.Token);
                var processed = gate.WaitForReadStartedAfter(clientBytesRead += FrameHeaderBytes + SettingBytes);
                await serverCodec.WriteFrameAsync(
                    BuildSettingsFrame(BuildSettingsPayload(Http2SettingId.InitialWindowSize, 65535)), cts.Token);
                await WithWatchdog(processed, cts.Token);

                // The raised window is not usable before the ACK, so the waiting upload was not released.
                Assert.IsFalse(windowSignal.Task.IsCompleted,
                    "the upload was woken by INITIAL_WINDOW_SIZE before the SETTINGS ACK (RFC 9113 Section 6.5.3)");
                writeLock.Release();

                // A PING makes the read loop write its queued control frames, the SETTINGS ACK first.
                await serverCodec.WriteFrameAsync(new Http2Frame
                {
                    Type = Http2FrameType.Ping,
                    Flags = Http2FrameFlags.None,
                    StreamId = 0,
                    Payload = new byte[8],
                    Length = 8
                }, cts.Token);

                while (true)
                {
                    var frame = await serverCodec.ReadFrameAsync(16384, cts.Token);
                    if (frame.Type == Http2FrameType.Settings && frame.HasFlag(Http2FrameFlags.Ack))
                        break;
                    Assert.AreNotEqual(Http2FrameType.Data, frame.Type,
                        "DATA used the raised INITIAL_WINDOW_SIZE before the SETTINGS ACK (RFC 9113 Section 6.5.3)");
                }

                // The ACK made the window usable: the upload goes out now.
                var data = await ReadMatchingFrameAsync(serverCodec, f => f.Type == Http2FrameType.Data, 5000);
                Assert.AreEqual(headers.StreamId, data.StreamId);
                Assert.AreEqual(body.Length, data.Length);
                Assert.IsTrue(data.HasFlag(Http2FrameFlags.EndStream));

                await RespondOkAsync(serverCodec, headers.StreamId, cts.Token);
                Assert.AreEqual(HttpStatusCode.OK, (await upload).StatusCode);
                conn.Dispose();
            });
        }

        [Test]
        public void InitializeAsync_UnderSynchronizationContext_PostsNoContinuation()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var duplex = new TestDuplexStream();
                var gate = new GatedWriteStream(duplex.ClientStream);
                var conn = new Http2Connection(gate, new Http2Options(), new StreamingOptions());
                // The 24-byte connection preface write completes asynchronously.
                var prefaceHeld = gate.BlockWrite(count => count == 24);
                var serverTask = Task.Run(() => RunServerHandshakeAsync(duplex.ServerStream, cts.Token));

                var context = new CountingSynchronizationContext();
                var previous = SynchronizationContext.Current;
                Task initialize;
                SynchronizationContext.SetSynchronizationContext(context);
                try
                {
                    initialize = conn.InitializeAsync(cts.Token);
                }
                finally
                {
                    SynchronizationContext.SetSynchronizationContext(previous);
                }

                await WithWatchdog(prefaceHeld, cts.Token);
                gate.Release();
                await WithWatchdog(initialize, cts.Token);
                await WithWatchdog(serverTask, cts.Token);

                Assert.AreEqual(0, context.PostCount,
                    "a transport await resumed on the caller's SynchronizationContext (ConfigureAwait(false) missing)");
                conn.Dispose();
            });
        }

        [Test]
        public void Dispose_StreamWriteBlocks_ReturnsWithoutWaitingForGoAway()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                BlockingWriteStream blocking = null;
                var (conn, _, _) = await CreateInitializedConnectionAsync(
                    cts.Token,
                    wrapClientStream: s => blocking = new BlockingWriteStream(s));

                // From now on every write blocks, like a socket whose send buffer is full.
                blocking.Block();
                var dispose = Task.Run(() => conn.Dispose());
                await WithWatchdog(blocking.WriteStarted, cts.Token);

                bool returned = await Task.WhenAny(dispose, Task.Delay(5000, cts.Token)) == dispose;
                blocking.Unblock();
                await WithWatchdog(dispose, cts.Token);

                Assert.IsTrue(returned, "Dispose waited for the GOAWAY write (#693)");
            });
        }

        [Test]
        public void HpackEncoder_EncodeAfterDispose_ThrowsConnectionClosedAndRentsNoBuffer()
        {
            using var encoder = new HpackEncoder();
            var headers = new List<(string Name, string Value)> { (":method", "GET"), (":path", "/") };
            encoder.Encode(headers);
            encoder.Dispose();

            long activeBefore = ByteArrayPool.GetDiagnostics().ActiveCount;
            var error = Assert.Throws<UHttpException>(() => encoder.Encode(headers));
            Assert.AreEqual(UHttpErrorType.NetworkError, error.HttpError.Type);
            Assert.AreEqual(activeBefore, ByteArrayPool.GetDiagnostics().ActiveCount, "Encode after Dispose rented a buffer");

            encoder.Dispose();
            Assert.AreEqual(activeBefore, ByteArrayPool.GetDiagnostics().ActiveCount, "a second Dispose returned a buffer twice");
        }

        [Test]
        public void Dispose_WhileRequestHoldsWriteLock_EncoderReleasedByTheHolder()
        {
            AssertAsync.Run(async () =>
            {
                long activeBaseline = ByteArrayPool.GetDiagnostics().ActiveCount;
                using var cts = new CancellationTokenSource(10000);
                var (conn, _, gate) = await CreateGatedConnectionAsync(cts.Token);

                // The request holds the write lock while its HEADERS frame (the encoder's output) is written.
                var headersHeld = gate.BlockWrite(count => count > LargestControlFrameBytes, holdUntilReleased: true);
                var request = SendGetAsync(conn, "/in-flight", cts.Token);
                await WithWatchdog(headersHeld, cts.Token);

                conn.Dispose();
                // Not _resourcesDisposed: it is set before the release is requested, so a write released in between
                // ends without a request to serve, and the disposing thread returns the buffer later (#1723).
                await TestWait.UntilAsync(() => ReadIntField(conn, "_encoderReleaseState") == 1,
                    "the dispose did not request the encoder release");
                Assert.IsNotNull(ReadEncoderBuffer(conn),
                    "the encoder buffer was returned while a request still writes the block encoded into it");

                gate.Release();
                try
                {
                    await WithWatchdog(request, cts.Token);
                    Assert.Fail("the request on the disposed connection must fail");
                }
                catch (UHttpException)
                {
                    // Expected: the connection was disposed.
                }

                // The holder releases the encoder when it releases the write lock.
                await TestWait.UntilAsync(() => ReadIntField(conn, "_encoderReleaseState") == 2,
                    "the last write-lock holder did not release the encoder");
                Assert.IsNull(ReadEncoderBuffer(conn), "the last write-lock holder returns the encoder buffer");
                Assert.LessOrEqual(ByteArrayPool.GetDiagnostics().ActiveCount, activeBaseline,
                    "pooled buffers outstanding after disposing a connection mid-dispatch");
            });
        }

        // --- helpers ---

        private static Task<UHttpResponse> SendGetAsync(Http2Connection conn, string path, CancellationToken ct)
        {
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com" + path));
            return conn.SendRequestAsync(request, new RequestContext(request), ct).AsTask();
        }

        /// <summary>Writes a 200 response that ends the stream; returns the bytes the client reads.</summary>
        private async Task<int> RespondOkAsync(Http2FrameCodec serverCodec, int streamId, CancellationToken ct)
        {
            var response = BuildResponseHeadersFrame(streamId, 200, endStream: true);
            await serverCodec.WriteFrameAsync(response, ct);
            return FrameHeaderBytes + response.Length;
        }

        private static Http2Frame BuildSettingsFrame(byte[] payload) => new Http2Frame
        {
            Type = Http2FrameType.Settings,
            Flags = Http2FrameFlags.None,
            StreamId = 0,
            Payload = payload,
            Length = payload.Length
        };

        private static async Task RunServerHandshakeAsync(Stream serverStream, CancellationToken ct)
        {
            var preface = new byte[24];
            int read = 0;
            while (read < preface.Length)
            {
                int n = await serverStream.ReadAsync(preface, read, preface.Length - read, ct);
                if (n == 0) throw new IOException("Unexpected end of stream");
                read += n;
            }

            var serverCodec = new Http2FrameCodec(serverStream);
            await serverCodec.ReadFrameAsync(16384, ct);
            await serverCodec.WriteFrameAsync(BuildSettingsFrame(Array.Empty<byte>()), ct);
            await serverCodec.WriteFrameAsync(new Http2Frame
            {
                Type = Http2FrameType.Settings,
                Flags = Http2FrameFlags.Ack,
                StreamId = 0,
                Payload = Array.Empty<byte>(),
                Length = 0
            }, ct);
            await serverCodec.ReadClientSettingsAckAsync(ct);
        }

        private static SemaphoreSlim GetWriteLock(Http2Connection conn)
        {
            var field = typeof(Http2Connection).GetField("_writeLock", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(field);
            return (SemaphoreSlim)field.GetValue(conn);
        }

        private static int ReadIntField(Http2Connection conn, string name)
        {
            var field = typeof(Http2Connection).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(field, name);
            return (int)field.GetValue(conn);
        }

        private static byte[] ReadEncoderBuffer(Http2Connection conn)
        {
            var encoderField = typeof(Http2Connection).GetField("_hpackEncoder", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(encoderField);
            var encoder = encoderField.GetValue(conn);
            var writerField = typeof(HpackEncoder).GetField("_outputBuffer", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(writerField);
            var writer = writerField.GetValue(encoder);
            var bufferField = writer.GetType().GetField("_buffer", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(bufferField);
            return (byte[])bufferField.GetValue(writer);
        }

        /// <summary>Yields until <paramref name="condition"/> holds; the token bounds the wait.</summary>
        private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
        {
            while (!condition())
            {
                ct.ThrowIfCancellationRequested();
                await Task.Yield();
            }
        }

        /// <summary>Counts continuations posted to it and runs them on the thread pool.</summary>
        private sealed class CountingSynchronizationContext : SynchronizationContext
        {
            private int _postCount;

            public int PostCount => Volatile.Read(ref _postCount);

            public override void Post(SendOrPostCallback d, object state)
            {
                Interlocked.Increment(ref _postCount);
                ThreadPool.QueueUserWorkItem(_ => d(state));
            }

            public override void Send(SendOrPostCallback d, object state)
            {
                Interlocked.Increment(ref _postCount);
                d(state);
            }
        }

        /// <summary>
        /// Stream decorator whose writes, synchronous and asynchronous, block once <see cref="Block"/> was
        /// called until <see cref="Unblock"/>, like a socket with a full send buffer. Disposal does not end
        /// a blocked write. Reads pass through.
        /// </summary>
        private sealed class BlockingWriteStream : Stream
        {
            private readonly Stream _inner;
            private readonly ManualResetEventSlim _unblocked = new ManualResetEventSlim(false);
            private readonly TaskCompletionSource<bool> _unblockedAsync =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> _writeStarted =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private volatile bool _blocking;

            public BlockingWriteStream(Stream inner) => _inner = inner;

            public Task WriteStarted => _writeStarted.Task;

            public void Block() => _blocking = true;

            public void Unblock()
            {
                _unblocked.Set();
                _unblockedAsync.TrySetResult(true);
            }

            public override bool CanRead => _inner.CanRead;
            public override bool CanWrite => _inner.CanWrite;
            public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                _inner.ReadAsync(buffer, offset, count, cancellationToken);

            public override void Write(byte[] buffer, int offset, int count)
            {
                if (_blocking)
                {
                    _writeStarted.TrySetResult(true);
                    _unblocked.Wait(TimeSpan.FromSeconds(30));
                }

                _inner.Write(buffer, offset, count);
            }

            public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                if (_blocking)
                {
                    _writeStarted.TrySetResult(true);
                    await _unblockedAsync.Task.ConfigureAwait(false);
                }

                await _inner.WriteAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
            }

            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (_blocking)
                {
                    _writeStarted.TrySetResult(true);
                    await _unblockedAsync.Task.ConfigureAwait(false);
                }

                await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            }

            public override void Flush() => _inner.Flush();

            public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    _inner.Dispose();
                base.Dispose(disposing);
            }
        }
    }
}
