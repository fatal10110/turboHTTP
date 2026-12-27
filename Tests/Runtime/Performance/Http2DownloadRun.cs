using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Performance
{
    /// <summary>
    /// One HTTP/2 download through the connection's own read loop (#724, #725): a scripted peer serves full
    /// DATA frames back to back, every stream read completes synchronously, and the peer's read call first
    /// lets the body reader consume the frames the loop has handled. So the read loop, the body source, the
    /// reader and the WINDOW_UPDATE writes all run on one thread and pooled buffers are recycled as in a steady
    /// download: the per-thread allocation counter and the pool counters are exact. The peer counts the
    /// flow-control credit it was granted and fails the run when a frame would exceed it.
    /// </summary>
    internal sealed class Http2DownloadRun
    {
        internal const int FramePayloadBytes = 16384;
        internal const int WarmupFrames = 128;
        internal const int MeasuredFrames = 1024;

        /// <summary>Stream reads the read loop issued for the measured frames.</summary>
        internal int StreamReads { get; private set; }

        /// <summary>Pooled arrays rented for the measured frames: a second one per frame is a payload copy.</summary>
        internal long PoolRents { get; private set; }

        /// <summary>Stream-level WINDOW_UPDATE frames the peer received for the measured frames.</summary>
        internal int StreamWindowUpdates { get; private set; }

        /// <summary>Bytes the read loop itself allocated (stream calls and the body reader excluded).</summary>
        internal long ReadLoopBytes { get; private set; }

        /// <summary>Bytes the body reader allocated, with the WINDOW_UPDATE writes its reads caused.</summary>
        internal long ReaderBytes { get; private set; }

        internal static async Task<Http2DownloadRun> RunAsync(CancellationToken ct)
        {
            var peer = new ScriptedPeer(ct);
            var connection = new Http2Connection(peer, new Http2Options(), new StreamingOptions());
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://phase22a.local/http2-download"));
            try
            {
                await connection.InitializeAsync(ct);
                await using var response = await connection.SendStreamingRequestAsync(request, new RequestContext(request), ct);

                var streams = Http2ActiveStreamTable.Of(connection);
                peer.StartBody(streams[ScriptedPeer.StreamId].ResponseBodySource);
                return await peer.Result;
            }
            finally
            {
                request.Dispose();
                connection.Dispose();
            }
        }

        private sealed class ScriptedPeer : Stream
        {
            internal const int StreamId = 1;
            private const int FrameHeaderBytes = Http2Constants.FrameHeaderSize;
            private const int FrameBytes = FrameHeaderBytes + FramePayloadBytes;

            private readonly TaskCompletionSource<Http2DownloadRun> _result =
                new TaskCompletionSource<Http2DownloadRun>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly object _gate = new object();
            private readonly CancellationToken _ct;
            private readonly byte[] _frame = new byte[FrameBytes];
            private readonly byte[] _readerBuffer = new byte[FramePayloadBytes];

            // Response bytes before the DATA frames, appended by the client's writes.
            private readonly MemoryStream _preamble = new MemoryStream();
            private int _preambleRead;
            private TaskCompletionSource<bool> _moreData;
            private Http2ResponseBodySource _body;

            // DATA phase: everything below runs on the read loop's thread.
            private long _served;
            private int _consumedFrames;
            private long _streamWindow = Http2Constants.DefaultInitialWindowSize;
            private long _connectionWindow = Http2Constants.DefaultInitialWindowSize;
            private int _reads;
            private int _streamWindowUpdates;
            private long _loopBytes;
            private long _readerBytes;
            private long _returnedToLoopAt;
            private long _enteredAt;
            private int _threadId;
            private Http2DownloadRun _start;

            internal ScriptedPeer(CancellationToken ct)
            {
                _ct = ct;
                WriteHeader(_frame, FramePayloadBytes, Http2FrameType.Data, Http2FrameFlags.None, StreamId);
                AppendFrame(Http2FrameType.Settings, Http2FrameFlags.None, 0, Array.Empty<byte>());
                AppendFrame(Http2FrameType.Settings, Http2FrameFlags.Ack, 0, Array.Empty<byte>());
            }

            internal Task<Http2DownloadRun> Result => _result.Task;

            internal void StartBody(Http2ResponseBodySource body)
            {
                lock (_gate)
                    _body = body;
                Signal();
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                var read = ReadAsync(new Memory<byte>(buffer, offset, count), cancellationToken).AsTask();
                // The Task<int> of the array overload is this stream's allocation, not the loop's.
                _returnedToLoopAt = GC.GetAllocatedBytesForCurrentThread();
                return read;
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                lock (_gate)
                {
                    int left = (int)_preamble.Length - _preambleRead;
                    if (left > 0)
                    {
                        int count = Math.Min(left, buffer.Length);
                        _preamble.GetBuffer().AsSpan(_preambleRead, count).CopyTo(buffer.Span);
                        _preambleRead += count;
                        return new ValueTask<int>(count);
                    }

                    if (_body == null)
                    {
                        _moreData = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        return WaitAndReadAsync(_moreData.Task, buffer, cancellationToken);
                    }
                }

                if (_result.Task.IsCompleted)
                    return WaitAndReadAsync(Task.Delay(Timeout.Infinite, cancellationToken), buffer, cancellationToken);

                try
                {
                    return new ValueTask<int>(ServeData(buffer.Span));
                }
                catch (Exception ex)
                {
                    _result.TrySetException(ex);
                    return new ValueTask<int>(0);
                }
            }

            private async ValueTask<int> WaitAndReadAsync(Task ready, Memory<byte> buffer, CancellationToken ct)
            {
                using (ct.Register(Signal))
                    await ready.ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                return await ReadAsync(buffer, ct).ConfigureAwait(false);
            }

            // One read call. It serves as many contiguous bytes as fit, as a TCP or TLS stream with enough
            // received data does; the loop has handled every frame that ended before the previous call returned.
            private int ServeData(Span<byte> destination)
            {
                _enteredAt = GC.GetAllocatedBytesForCurrentThread();
                _loopBytes += _enteredAt - _returnedToLoopAt;
                _reads++;

                while ((_consumedFrames + 1L) * FrameBytes <= _served)
                {
                    ConsumeFrame();
                    if (_consumedFrames == WarmupFrames)
                        BeginMeasurement();
                    else if (_consumedFrames == WarmupFrames + MeasuredFrames)
                        EndMeasurement();
                }

                _readerBytes += GC.GetAllocatedBytesForCurrentThread() - _enteredAt;

                int count = 0;
                while (count < destination.Length)
                {
                    int offset = (int)(_served % FrameBytes);
                    if (offset == 0)
                    {
                        if (_streamWindow < FramePayloadBytes || _connectionWindow < FramePayloadBytes)
                        {
                            if (count > 0)
                                break;
                            throw new InvalidOperationException(
                                "The peer has no window left (stream " + _streamWindow + ", connection " + _connectionWindow + ").");
                        }

                        _streamWindow -= FramePayloadBytes;
                        _connectionWindow -= FramePayloadBytes;
                    }

                    int take = Math.Min(destination.Length - count, FrameBytes - offset);
                    _frame.AsSpan(offset, take).CopyTo(destination.Slice(count));
                    count += take;
                    _served += take;
                }

                _returnedToLoopAt = GC.GetAllocatedBytesForCurrentThread();
                return count;
            }

            private void ConsumeFrame()
            {
                for (int read = 0; read < FramePayloadBytes;)
                {
                    var pending = _body.ReadAsync(_readerBuffer, _ct);
                    if (!pending.IsCompleted)
                        throw new InvalidOperationException("The body read did not complete synchronously.");
                    read += pending.Result;
                }

                _consumedFrames++;
            }

            private void BeginMeasurement()
            {
                _threadId = Environment.CurrentManagedThreadId;
                _reads = 0;
                _streamWindowUpdates = 0;
                _loopBytes = 0;
                _start = new Http2DownloadRun { PoolRents = ByteArrayPool.GetDiagnostics().RentCount };
                _readerBytes = _enteredAt - GC.GetAllocatedBytesForCurrentThread();
            }

            private void EndMeasurement()
            {
                if (_threadId != Environment.CurrentManagedThreadId)
                    throw new InvalidOperationException("The read loop changed threads during the measured frames.");

                _start.StreamReads = _reads;
                _start.PoolRents = ByteArrayPool.GetDiagnostics().RentCount - _start.PoolRents;
                _start.StreamWindowUpdates = _streamWindowUpdates;
                _start.ReadLoopBytes = _loopBytes;
                _start.ReaderBytes = _readerBytes + GC.GetAllocatedBytesForCurrentThread() - _enteredAt;
                _result.TrySetResult(_start);
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                OnClientWrite(new ReadOnlySpan<byte>(buffer, offset, count));
                return Task.CompletedTask;
            }

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                OnClientWrite(buffer.Span);
                return default;
            }

            // RFC 9113 Section 6.9.2: SETTINGS_INITIAL_WINDOW_SIZE sets the stream window, not the connection's.
            private void ApplySettings(ReadOnlySpan<byte> payload)
            {
                for (; payload.Length >= 6; payload = payload.Slice(6))
                {
                    if (((payload[0] << 8) | payload[1]) == (int)Http2SettingId.InitialWindowSize)
                        _streamWindow = (payload[2] << 24) | (payload[3] << 16) | (payload[4] << 8) | payload[5];
                }
            }

            // The client writes the preface and each frame of this run with one call.
            private void OnClientWrite(ReadOnlySpan<byte> bytes)
            {
                if (bytes.Length < FrameHeaderBytes || bytes.Length == Http2Constants.ConnectionPreface.Length)
                    return;

                var type = (Http2FrameType)bytes[3];
                if (type == Http2FrameType.Headers)
                {
                    // HPACK static index 8: ":status: 200".
                    AppendFrame(Http2FrameType.Headers, Http2FrameFlags.EndHeaders, StreamId, new byte[] { 0x88 });
                    Signal();
                }
                else if (type == Http2FrameType.Settings)
                {
                    ApplySettings(bytes.Slice(FrameHeaderBytes));
                }
                else if (type == Http2FrameType.WindowUpdate)
                {
                    int increment = (bytes[9] << 24) | (bytes[10] << 16) | (bytes[11] << 8) | bytes[12];
                    if (bytes[8] == 0)
                    {
                        _connectionWindow += increment;
                    }
                    else
                    {
                        _streamWindow += increment;
                        _streamWindowUpdates++;
                    }
                }
            }

            private void AppendFrame(Http2FrameType type, Http2FrameFlags flags, int streamId, byte[] payload)
            {
                var frame = new byte[FrameHeaderBytes + payload.Length];
                WriteHeader(frame, payload.Length, type, flags, streamId);
                payload.CopyTo(frame, FrameHeaderBytes);
                lock (_gate)
                    _preamble.Write(frame, 0, frame.Length);
            }

            private static void WriteHeader(byte[] frame, int length, Http2FrameType type, Http2FrameFlags flags, int streamId)
            {
                frame[0] = (byte)(length >> 16);
                frame[1] = (byte)(length >> 8);
                frame[2] = (byte)length;
                frame[3] = (byte)type;
                frame[4] = (byte)flags;
                frame[8] = (byte)streamId;
            }

            private void Signal()
            {
                TaskCompletionSource<bool> waiter;
                lock (_gate)
                {
                    waiter = _moreData;
                    _moreData = null;
                }

                waiter?.TrySetResult(true);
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

            public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }
}
