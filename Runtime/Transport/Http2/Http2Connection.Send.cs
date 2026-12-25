#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Transport.Http2
{
    internal partial class Http2Connection
    {
        /// <summary>
        /// Writes a HEADERS frame (plus CONTINUATION frames) carrying <paramref name="headerBlock"/>.
        /// The caller holds <see cref="_writeLock"/> for the whole call, the block was encoded in the
        /// same hold, and the frames are written with the connection token only: a header block is
        /// contiguous on the wire and never left unterminated (RFC 9113 Sections 4.3 and 6.10).
        /// </summary>
        private async Task SendHeadersAsync(
            int streamId,
            ReadOnlyMemory<byte> headerBlock,
            bool endStream)
        {
            int maxPayload = Volatile.Read(ref _sendMaxFrameSize);

            if (headerBlock.Length <= maxPayload)
            {
                var flags = Http2FrameFlags.EndHeaders;
                if (endStream) flags |= Http2FrameFlags.EndStream;

                await WriteFrameLockedAsync(
                        Http2FrameType.Headers,
                        flags,
                        streamId,
                        headerBlock)
                    .ConfigureAwait(false);
            }
            else
            {
                int offset = 0;
                bool first = true;

                while (offset < headerBlock.Length)
                {
                    int remaining = headerBlock.Length - offset;
                    int chunkSize = Math.Min(remaining, maxPayload);
                    var payload = headerBlock.Slice(offset, chunkSize);
                    offset += chunkSize;

                    bool isLast = offset >= headerBlock.Length;
                    var frameType = first ? Http2FrameType.Headers : Http2FrameType.Continuation;
                    var flags = first && endStream ? Http2FrameFlags.EndStream : Http2FrameFlags.None;
                    if (isLast)
                        flags |= Http2FrameFlags.EndHeaders;

                    await WriteFrameLockedAsync(
                            frameType,
                            flags,
                            streamId,
                            payload,
                            flush: isLast)
                        .ConfigureAwait(false);
                    first = false;
                }
            }
        }

        /// <summary>
        /// Writes one frame while the caller holds <see cref="_writeLock"/>. A started frame is
        /// finished with the connection token only, never the request token: request cancellation
        /// must not leave a partial frame on the wire (RFC 9113 Section 4.1). Any write failure leaves
        /// the peer's view of the framing undefined, so the connection is failed.
        /// </summary>
        private async Task WriteFrameLockedAsync(
            Http2FrameType type,
            Http2FrameFlags flags,
            int streamId,
            ReadOnlyMemory<byte> payload,
            bool flush = true)
        {
            try
            {
                await WatchForStall(_codec.WriteFrameAsync(type, flags, streamId, payload, _cts.Token, flush))
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                FailConnectionAfterWriteError(ex);
                throw;
            }
        }

        /// <summary>
        /// Returns <paramref name="write"/>, a frame write that just started, after making sure maintenance runs
        /// while it is pending: the send-stall bound (<see cref="FailConnectionIfSendStalled"/>) also covers a
        /// control frame written while no stream is open. With a stream open maintenance runs already, and it
        /// does not stop while a write is in flight (<see cref="TryStopMaintenance"/>).
        /// </summary>
        private Task WatchForStall(Task write)
        {
            if (!write.IsCompleted && OpenStreamCount == 0)
                StartMaintenance();
            return write;
        }

        private void FailConnectionAfterWriteError(Exception ex)
        {
            try
            {
                FailAllStreams(ex as UHttpException ?? new UHttpException(new UHttpError(
                    UHttpErrorType.NetworkError,
                    "HTTP/2 frame write failed; the connection is closed",
                    ex)));
            }
            catch (ObjectDisposedException)
            {
                // Connection resources were already released by Dispose.
            }
        }

        // --- Outbound control-frame queue (#686) ---

        /// <summary>
        /// A queued control frame. Its payload (at most 8 bytes) is stored big-endian in
        /// <see cref="Payload"/>, so a queued frame owns no pooled buffer.
        /// </summary>
        private readonly struct QueuedControlFrame
        {
            public readonly Http2FrameType Type;
            public readonly Http2FrameFlags Flags;
            public readonly int StreamId;
            public readonly int PayloadLength;
            public readonly long Payload;

            public QueuedControlFrame(
                Http2FrameType type, Http2FrameFlags flags, int streamId, int payloadLength, long payload)
            {
                Type = type;
                Flags = flags;
                StreamId = streamId;
                PayloadLength = payloadLength;
                Payload = payload;
            }
        }

        private void QueueRstStream(int streamId, Http2ErrorCode errorCode) =>
            QueueControlFrame(CreateRstStreamFrame(streamId, errorCode));

        private static QueuedControlFrame CreateRstStreamFrame(int streamId, Http2ErrorCode errorCode) =>
            new QueuedControlFrame(
                Http2FrameType.RstStream, Http2FrameFlags.None, streamId, 4, (long)(uint)errorCode << 32);

        private static QueuedControlFrame CreateWindowUpdateFrame(int streamId, int increment) =>
            new QueuedControlFrame(
                Http2FrameType.WindowUpdate, Http2FrameFlags.None, streamId, 4, (long)(increment & 0x7FFFFFFF) << 32);

        // Client-initiated GOAWAY uses lastStreamId=0 (the first four bytes): server push is disabled.
        private static QueuedControlFrame CreateGoAwayFrame(Http2ErrorCode errorCode) =>
            new QueuedControlFrame(Http2FrameType.GoAway, Http2FrameFlags.None, 0, 8, (long)(uint)errorCode);

        /// <summary>
        /// The one writer of control frames (#695): WINDOW_UPDATE, RST_STREAM, PING and its ACK, the
        /// SETTINGS ACK and GOAWAY, queued (<see cref="WriteQueuedControlFramesLockedAsync"/>) or written
        /// directly (<see cref="SendControlFrameAsync"/>, <see cref="SendGoAwayAsync"/>,
        /// <see cref="StartGoAwayOnDispose"/>). The caller holds <see cref="_writeLock"/>, which owns
        /// <see cref="_controlFramePayload"/>: the struct's payload is encoded there, and the codec writes a
        /// frame this small from its own buffer, so no frame rents a buffer or allocates a closure. Failure
        /// policy: <see cref="WriteFrameLockedAsync"/> (connection token; a failed write fails the connection).
        /// The dispose GOAWAY (<paramref name="disposing"/>) writes with <see cref="CancellationToken.None"/>,
        /// because Dispose cancelled the connection token first, and leaves failing the streams to Dispose,
        /// which fails them with its own cause right after (#693); the stream close that follows bounds the
        /// write.
        /// </summary>
        private Task WriteControlFrameLockedAsync(in QueuedControlFrame frame, bool flush = true, bool disposing = false)
        {
            var payload = _controlFramePayload;
            for (int i = 0; i < frame.PayloadLength; i++)
                payload[i] = (byte)(frame.Payload >> (56 - (8 * i)));

            var memory = new ReadOnlyMemory<byte>(payload, 0, frame.PayloadLength);
            if (disposing)
                return _codec.WriteFrameAsync(frame.Type, frame.Flags, frame.StreamId, memory, CancellationToken.None);

            return WriteFrameLockedAsync(frame.Type, frame.Flags, frame.StreamId, memory, flush);
        }

        /// <summary>
        /// Queues <paramref name="frame"/> for the current or next <see cref="_writeLock"/> holder and
        /// returns without waiting: the read loop never waits for the lock (#686), so a DATA write held
        /// by TCP back-pressure does not stop inbound processing (the WINDOW_UPDATE that upload needs,
        /// PING, response data). When the lock is free the frame is written now by a drain that owns
        /// the lock. Throws <see cref="Http2ProtocolException"/> (ENHANCE_YOUR_CALM) when the queue is
        /// full (RFC 9113 Section 10.5): the peer makes us produce control frames faster than we can
        /// write them.
        /// </summary>
        private void QueueControlFrame(in QueuedControlFrame frame)
        {
            if (EnqueueControlFrame(frame))
                TryStartControlFrameDrain();
        }

        /// <summary>
        /// Adds <paramref name="frame"/> to the queue without starting a drain. Returns false (nothing
        /// queued) once the connection is failing or disposed; throws ENHANCE_YOUR_CALM when full.
        /// </summary>
        private bool EnqueueControlFrame(in QueuedControlFrame frame)
        {
            if (_cts.IsCancellationRequested)
                return false;

            lock (_controlFrameQueue)
            {
                if (_controlFrameQueue.Count - _queuedStreamWindowUpdates >= MaxQueuedControlFrames)
                {
                    throw new Http2ProtocolException(Http2ErrorCode.EnhanceYourCalm,
                        "Too many HTTP/2 control frames are waiting to be written (limit " +
                        MaxQueuedControlFrames.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")");
                }

                _controlFrameQueue.Enqueue(frame);
                Volatile.Write(ref _queuedControlFrameCount, _controlFrameQueue.Count);
            }

            return true;
        }

        /// <summary>
        /// Counts consumed bytes as stream credit and, once the threshold is reached, queues the stream's
        /// WINDOW_UPDATE without starting a drain. The entry only names the stream: its increment is taken when
        /// it is written (<see cref="TryTakeStreamCredit"/>), so credit that arrives while the write lock is held
        /// joins it and a stream has at most one entry. Returns true when an entry was queued. The caller
        /// holds a lease on <paramref name="stream"/>.
        /// </summary>
        private bool EnqueueStreamWindowUpdateIfDue(Http2Stream stream, int streamId, int consumedBytes)
        {
            if (_cts.IsCancellationRequested)
                return false;

            lock (_controlFrameQueue)
            {
                if (!stream.AddConsumedRecvBytes(consumedBytes, _streamWindowUpdateThreshold))
                    return false;

                _controlFrameQueue.Enqueue(CreateWindowUpdateFrame(streamId, 0));
                _queuedStreamWindowUpdates++;
                Volatile.Write(ref _queuedControlFrameCount, _controlFrameQueue.Count);
                return true;
            }
        }

        /// <summary>
        /// Writes the queued control frames now when <see cref="_writeLock"/> is free, without waiting
        /// for it. When it is held, the holder writes them before it releases (<see cref="ReleaseWriteLockAsync"/>).
        /// The drain owns the lock it took and never throws; it continues on its own when a write
        /// does not complete synchronously, so the caller (the read loop) is not held by the socket.
        /// </summary>
        private void TryStartControlFrameDrain()
        {
            // Full fence between the queue-count store (EnqueueControlFrame) and the semaphore probe:
            // pairs with the fence after Release in the holder's re-check (Dekker handshake).
            Interlocked.MemoryBarrier();
            if (_writeLock.Wait(0))
                _ = DrainControlFramesAndReleaseAsync();
        }

        /// <summary>
        /// Releases <see cref="_writeLock"/>, first writing every queued control frame (and releasing the
        /// HPACK encoder when <see cref="FinalizeResourceDispose"/> asked for it, #692). Every async
        /// holder releases through here, so a frame queued while the lock was held is written by that
        /// holder. A frame queued between the holder's last check and its release is not lost: the
        /// queuer stores the count, then a full fence, then probes <c>Wait(0)</c>; the holder releases,
        /// then a full fence, then re-reads the count. Neither lock release, a volatile write nor
        /// <c>SemaphoreSlim.Wait(0)</c> orders a store before a later load (ECMA-335 I.12.6.5), so
        /// both sides use <see cref="Interlocked.MemoryBarrier"/>: at least one of them sees the
        /// other, and the frame is drained by the queuer, this holder, or the next holder. Never throws.
        /// </summary>
        private ValueTask ReleaseWriteLockAsync()
        {
            if (!HasWriteLockWorkPending())
            {
                _writeLock.Release();
                Interlocked.MemoryBarrier();
                if (!HasWriteLockWorkPending() || !_writeLock.Wait(0))
                    return default;
            }

            return new ValueTask(DrainControlFramesAndReleaseAsync());
        }

        /// <summary>
        /// Work only a <see cref="_writeLock"/> holder may do: queued control frames, or the HPACK encoder
        /// release that <see cref="FinalizeResourceDispose"/> requested while the lock was held (#692).
        /// </summary>
        private bool HasWriteLockWorkPending() =>
            Volatile.Read(ref _queuedControlFrameCount) != 0 || Volatile.Read(ref _encoderReleaseState) == 1;

        /// <summary>
        /// Returns the HPACK encoder's buffer when its release was requested. The caller holds
        /// <see cref="_writeLock"/>, which every <see cref="HpackEncoder.Encode"/> caller holds until the
        /// encoded block is written, so the buffer has no other user. Runs once.
        /// </summary>
        private void ReleaseEncoderIfRequestedLocked()
        {
            if (Volatile.Read(ref _encoderReleaseState) != 1)
                return;

            _hpackEncoder.Dispose();
            Volatile.Write(ref _encoderReleaseState, 2);
        }

        /// <summary>The caller holds <see cref="_writeLock"/>; this releases it. Never throws.</summary>
        private async Task DrainControlFramesAndReleaseAsync()
        {
            do
            {
                try
                {
                    await WriteQueuedControlFramesLockedAsync().ConfigureAwait(false);
                }
                finally
                {
                    ReleaseEncoderIfRequestedLocked();
                    _writeLock.Release();
                    // Full fence before the re-check below (see ReleaseWriteLockAsync).
                    Interlocked.MemoryBarrier();
                }
            }
            while (HasWriteLockWorkPending() && _writeLock.Wait(0));
        }

        /// <summary>
        /// Writes the queued control frames in queue order while the caller holds
        /// <see cref="_writeLock"/>, flushing after the last. A failed connection drops them: a write
        /// failure has already failed it (<see cref="WriteFrameLockedAsync"/>). A stream WINDOW_UPDATE
        /// whose stream is closed for receive is dropped (<see cref="TryTakeStreamCredit"/>, #1572). Never throws.
        /// </summary>
        private async Task WriteQueuedControlFramesLockedAsync()
        {
            // The next frame is taken before the current one is written: a frame written with flush: false is
            // then always followed by a written one, so the last frame written flushes. A closed-stream check
            // made when a frame was taken stays valid for the whole hold, because a RST_STREAM is written
            // only by a lock holder.
            bool hasNext = false;
            QueuedControlFrame next = default;
            while (true)
            {
                QueuedControlFrame frame = next;
                if (!hasNext && !TryDequeueControlFrame(out frame))
                    return;

                hasNext = TryDequeueControlFrame(out next);

                if (_cts.IsCancellationRequested)
                {
                    DropQueuedControlFrames();
                    return;
                }

                // The peer's raised SETTINGS values become usable in this hold, right before their ACK (#704).
                if (frame.Type == Http2FrameType.Settings && (frame.Flags & Http2FrameFlags.Ack) != 0)
                    ApplyAcknowledgedSettingsLocked();

                try
                {
                    await WriteControlFrameLockedAsync(frame, flush: !hasNext).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    DropQueuedControlFrames();
                    return;
                }
            }
        }

        private void DropQueuedControlFrames()
        {
            lock (_controlFrameQueue)
            {
                _controlFrameQueue.Clear();
                _queuedStreamWindowUpdates = 0;
                Volatile.Write(ref _queuedControlFrameCount, 0);
            }
        }

        /// <summary>
        /// Takes the next queued control frame to write; false when there is none. The caller holds
        /// <see cref="_writeLock"/> and writes every frame it took, in order, unless the connection failed.
        /// </summary>
        private bool TryDequeueControlFrame(out QueuedControlFrame frame)
        {
            while (true)
            {
                bool isStreamWindowUpdate;
                lock (_controlFrameQueue)
                {
                    if (_controlFrameQueue.Count == 0)
                    {
                        frame = default;
                        return false;
                    }

                    frame = _controlFrameQueue.Dequeue();
                    isStreamWindowUpdate = frame.Type == Http2FrameType.WindowUpdate && frame.StreamId != 0;
                    if (isStreamWindowUpdate)
                        _queuedStreamWindowUpdates--;
                    Volatile.Write(ref _queuedControlFrameCount, _controlFrameQueue.Count);
                }

                if (!isStreamWindowUpdate)
                    return true;

                int increment = TryTakeStreamCredit(frame.StreamId);
                if (increment > 0)
                {
                    frame = CreateWindowUpdateFrame(frame.StreamId, increment);
                    return true;
                }
            }
        }

        /// <summary>
        /// Takes the stream's unadvertised credit for the WINDOW_UPDATE about to be written and adds it to the
        /// local receive window first (RFC 9113 Section 6.9): once the frame is on the wire the peer may send
        /// DATA with it, which the read loop must already count. Returns 0, and the entry is dropped, when the
        /// stream is closed for receive (#1565, #1572): every RST_STREAM the client sends is queued or written
        /// only after its stream left <see cref="_activeStreams"/>, and only a lock holder writes frames, so this
        /// check under <see cref="_writeLock"/> sees every reset already on the wire and a stream WINDOW_UPDATE
        /// never follows the client's own RST_STREAM (Section 5.1).
        /// </summary>
        private int TryTakeStreamCredit(int streamId)
        {
            if (!TryAcquireActiveStream(streamId, out var stream))
                return 0;

            try
            {
                if (stream.IsRemoteClosed)
                    return 0;

                int increment;
                lock (_controlFrameQueue)
                    increment = stream.TakeConsumedRecvBytes();
                stream.AdjustRecvWindowSize(increment);
                return increment;
            }
            finally
            {
                // Outside the queue lock: releasing the last reference returns the stream to the pool.
                stream.ReleaseLease();
            }
        }

        private async Task<long> SendDataAsync(
            int streamId,
            UHttpRequestBody content,
            IReadOnlyList<string> withheldTrailers,
            Http2Stream stream,
            CancellationToken ct)
        {
            if (content == null)
                throw new ArgumentNullException(nameof(content));

            if (content.TryGetBufferedData(out var buffered))
            {
                if (buffered.IsEmpty)
                {
                    var trailers = CollectRequestTrailers(content.TrailerProvider, withheldTrailers, stream);
                    if (trailers != null)
                    {
                        await SendTrailingHeadersAsync(streamId, trailers, stream, ct)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await SendEmptyEndStreamDataFrameAsync(streamId, stream, ct).ConfigureAwait(false);
                    }

                    return 0;
                }

                // Trailers are collected (not encoded) before the body so the final DATA frame knows
                // whether it carries END_STREAM; they are encoded at send time.
                var bufferedTrailers = CollectRequestTrailers(content.TrailerProvider, withheldTrailers, stream);
                var totalBufferedBytes = await SendBufferedDataAsync(
                        streamId,
                        buffered,
                        stream,
                        endStreamOnFinalFrame: bufferedTrailers == null,
                        ct)
                    .ConfigureAwait(false);

                if (bufferedTrailers != null)
                {
                    await SendTrailingHeadersAsync(streamId, bufferedTrailers, stream, ct)
                        .ConfigureAwait(false);
                }

                return totalBufferedBytes;
            }

            RequestBodyReadSession openedSession;
            try
            {
                openedSession = await content.OpenReadSessionAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsBodySourceFault(ex, ct))
            {
                throw Http11RequestException.FromBodySource(ex);
            }

            using var session = openedSession;
            return await SendStreamingDataAsync(
                    streamId, session, content.TrailerProvider, stream, ct, withheldTrailers)
                .ConfigureAwait(false);
        }

        // ValueTask: called once per streamed body chunk and normally completes synchronously; a Task<long>
        // result would be allocated per chunk (#1263, Http2StreamedUploadAllocationTests).
        // With writeLockHeld the caller passes on the _writeLock hold it wrote HEADERS in, so the first DATA
        // frame follows them with no other frame in between (#720); this method releases it on every path.
        // The body is then not empty.
        private async ValueTask<long> SendBufferedDataAsync(
            int streamId,
            ReadOnlyMemory<byte> body,
            Http2Stream stream,
            bool endStreamOnFinalFrame,
            CancellationToken ct,
            bool writeLockHeld = false)
        {
            int offset = 0;
            long totalBytesSent = 0;
            while (offset < body.Length)
            {
                if (!writeLockHeld)
                {
                    // Stop when the stream was reset or abandoned; a started or completed response does not
                    // stop the upload while the peer grants window (RFC 9113 Section 8.1, #710).
                    if (stream.IsRequestBodyAborted)
                        break;

                    if (GetDataPayloadSize(stream, body.Length - offset) <= 0)
                    {
                        await WaitForSendWindowAsync(streamId, stream, ct).ConfigureAwait(false);
                        continue;
                    }

                    await _writeLock.WaitAsync(ct).ConfigureAwait(false);
                    writeLockHeld = true;
                }

                int bytesSent = 0;
                try
                {
                    // Re-checked under _writeLock: the read loop fails a stream before it queues that
                    // stream's RST_STREAM, which a _writeLock holder writes when it releases the lock,
                    // so no DATA follows our own reset (#686).
                    if (stream.IsRequestBodyAborted)
                        break;

                    int actualAvailable = GetDataPayloadSize(stream, body.Length - offset);
                    if (actualAvailable <= 0)
                    {
                        writeLockHeld = false;
                        await ReleaseWriteLockAsync().ConfigureAwait(false);
                        await WaitForSendWindowAsync(streamId, stream, ct).ConfigureAwait(false);
                        continue;
                    }

                    bool isLast = endStreamOnFinalFrame && (offset + actualAvailable) >= body.Length;

                    // The body slice goes to Http2FrameCodec.WriteFrameAsync as it is; the codec reads it
                    // until the write ends. The dispatch hold on the body keeps this memory out of its
                    // pool, even when the request is disposed meanwhile (#1686).
                    // Debit BEFORE the write, still under _writeLock (RFC 9113 Section 6.9.1). Once
                    // the frame is on the wire the peer may legally answer with a WINDOW_UPDATE for it;
                    // the read loop must see the debited window or a window already at 2^31-1 would
                    // overflow into a spurious FLOW_CONTROL_ERROR. The write below is not
                    // request-cancellable and any write failure fails the whole connection, so a
                    // debit for a frame that never completes is never observed by a live sender.
                    Interlocked.Add(ref _connectionSendWindow, -actualAvailable);
                    stream.AdjustSendWindowSize(-actualAvailable);

                    await WriteFrameLockedAsync(
                            Http2FrameType.Data,
                            isLast ? Http2FrameFlags.EndStream : Http2FrameFlags.None,
                            streamId,
                            body.Slice(offset, actualAvailable))
                        .ConfigureAwait(false);
                    if (isLast)
                        OnRequestEndStreamSent(stream);

                    bytesSent = actualAvailable;
                }
                finally
                {
                    if (writeLockHeld)
                    {
                        writeLockHeld = false;
                        await ReleaseWriteLockAsync().ConfigureAwait(false);
                    }
                }

                offset += bytesSent;
                totalBytesSent += bytesSent;
            }

            return totalBytesSent;
        }

        /// <summary>
        /// The payload size of the next DATA frame, 0 or less while a send window is closed (RFC 9113 Section
        /// 6.9.1). What fits the peer's MAX_FRAME_SIZE goes in one frame; of more, the frame takes only what
        /// fills whole TLS records with its header, or the 9 bytes of the header would cost a record of their
        /// own per frame (#1704).
        /// </summary>
        private int GetDataPayloadSize(Http2Stream stream, int bodyBytesLeft)
        {
            int sendable = Math.Min(
                Interlocked.CompareExchange(ref _connectionSendWindow, 0, 0),
                SendableStreamWindow(stream));
            sendable = Math.Min(sendable, bodyBytesLeft);
            int maxFrameSize = Volatile.Read(ref _sendMaxFrameSize);
            return sendable <= maxFrameSize ? sendable : Http2FrameCodec.GetRecordFillingPayloadSize(maxFrameSize);
        }

        /// <summary>
        /// How much of a streamed body to read at once into a buffer of <paramref name="bufferBytes"/> while
        /// more follows: whole record-filling DATA frames (<see cref="GetDataPayloadSize"/>), so a read does not
        /// end in a small tail frame. The whole buffer when it is smaller than one such frame.
        /// </summary>
        private int GetStreamedReadSize(int bufferBytes)
        {
            int payload = Http2FrameCodec.GetRecordFillingPayloadSize(
                Math.Min(bufferBytes, Volatile.Read(ref _sendMaxFrameSize)));
            return bufferBytes - bufferBytes % payload;
        }

        /// <summary>
        /// Streams a request body read session as DATA frames within the send windows, then ends the
        /// stream with END_STREAM or the trailers. Internal, not private, for the per-DATA-frame allocation
        /// gate (#1263, Tests/Runtime/Performance/Http2StreamedUploadRun.cs).
        /// </summary>
        internal async Task<long> SendStreamingDataAsync(
            int streamId,
            RequestBodyReadSession session,
            Func<HttpHeaders> trailerProvider,
            Http2Stream stream,
            CancellationToken ct,
            IReadOnlyList<string> withheldTrailers = null)
        {
            byte[] buffer = null;
            long totalBytesSent = 0;
            try
            {
                long? remaining = session.ContentLength;
                if (remaining.HasValue)
                {
                    if (remaining.Value == 0)
                    {
                        // An empty known-length body still ends the stream (RFC 9113 Section 8.1): HEADERS
                        // went out without END_STREAM because trailers were configured, so the trailers
                        // (or, when the provider returns none, an empty DATA frame) carry END_STREAM, as for
                        // an empty buffered body. Without it the dispatch resets the stream with CANCEL.
                        var emptyBodyTrailers = CollectRequestTrailers(trailerProvider, withheldTrailers, stream);
                        if (emptyBodyTrailers != null)
                        {
                            await SendTrailingHeadersAsync(streamId, emptyBodyTrailers, stream, ct)
                                .ConfigureAwait(false);
                        }
                        else
                        {
                            await SendEmptyEndStreamDataFrameAsync(streamId, stream, ct).ConfigureAwait(false);
                        }

                        return 0;
                    }

                    while (remaining.Value > 0)
                    {
                        if (stream.IsRequestBodyAborted)
                            return totalBytesSent;

                        if (buffer == null)
                            buffer = ByteArrayPool.Rent(_streamingSendBufferBytes);

                        int bytesToRead = remaining.Value > buffer.Length
                            ? GetStreamedReadSize(buffer.Length)
                            : (int)remaining.Value;
                        int bytesRead;
                        try
                        {
                            bytesRead = await session.ReadAsync(
                                    new Memory<byte>(buffer, 0, bytesToRead),
                                    ct)
                                .ConfigureAwait(false);
                        }
                        catch (Exception ex) when (IsBodySourceFault(ex, ct))
                        {
                            throw Http11RequestException.FromBodySource(ex);
                        }

                        if (bytesRead <= 0)
                        {
                            // The declared length cannot be honored (RFC 9110 Section 8.6, RFC 9113
                            // Section 8.1.1): the caller's fault, never replayed (#1345).
                            throw new Http11RequestException(
                                "Request body ended before the declared Content-Length was fully produced.");
                        }

                        remaining -= bytesRead;
                        List<(string Name, string Value)> trailers = null;
                        if (remaining.Value == 0)
                            trailers = CollectRequestTrailers(trailerProvider, withheldTrailers, stream);

                        totalBytesSent += await SendBufferedDataAsync(
                                streamId,
                                new ReadOnlyMemory<byte>(buffer, 0, bytesRead),
                                stream,
                                endStreamOnFinalFrame: remaining.Value == 0 && trailers == null,
                                ct)
                            .ConfigureAwait(false);

                        if (trailers != null)
                        {
                            await SendTrailingHeadersAsync(streamId, trailers, stream, ct)
                                .ConfigureAwait(false);
                        }
                    }

                    return totalBytesSent;
                }

                while (true)
                {
                    if (stream.IsRequestBodyAborted)
                        return totalBytesSent;

                    if (buffer == null)
                        buffer = ByteArrayPool.Rent(_streamingSendBufferBytes);

                    int bytesRead;
                    try
                    {
                        bytesRead = await session.ReadAsync(
                                new Memory<byte>(buffer, 0, GetStreamedReadSize(buffer.Length)),
                                ct)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex) when (IsBodySourceFault(ex, ct))
                    {
                        throw Http11RequestException.FromBodySource(ex);
                    }

                    if (bytesRead == 0)
                    {
                        var trailers = CollectRequestTrailers(trailerProvider, withheldTrailers, stream);
                        if (trailers != null)
                        {
                            await SendTrailingHeadersAsync(streamId, trailers, stream, ct)
                                .ConfigureAwait(false);
                            return totalBytesSent;
                        }

                        // Unknown-length bodies signal stream completion with an explicit
                        // zero-length END_STREAM frame once EOF is observed.
                        await SendEmptyEndStreamDataFrameAsync(streamId, stream, ct).ConfigureAwait(false);
                        return totalBytesSent;
                    }

                    totalBytesSent += await SendBufferedDataAsync(
                            streamId,
                            new ReadOnlyMemory<byte>(buffer, 0, bytesRead),
                            stream,
                            endStreamOnFinalFrame: false,
                            ct)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                if (buffer != null)
                    ByteArrayPool.Return(buffer);
            }
        }

        private async Task SendEmptyEndStreamDataFrameAsync(
            int streamId,
            Http2Stream stream,
            CancellationToken ct)
        {
            if (stream.IsRequestBodyAborted)
                return;

            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (stream.IsRequestBodyAborted)
                    return;

                await WriteFrameLockedAsync(
                        Http2FrameType.Data,
                        Http2FrameFlags.EndStream,
                        streamId,
                        ReadOnlyMemory<byte>.Empty)
                    .ConfigureAwait(false);
                OnRequestEndStreamSent(stream);
            }
            finally
            {
                await ReleaseWriteLockAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Encodes and writes the request trailer block in ONE <see cref="_writeLock"/> hold, so the
        /// encoder output is consumed before any other block is encoded and the encoder's dynamic
        /// table evolves in wire order (RFC 7541 Section 2.2). When the trailers are skipped (the
        /// upload was aborted) nothing is encoded, so encoder state is untouched.
        /// </summary>
        private async Task SendTrailingHeadersAsync(
            int streamId,
            List<(string Name, string Value)> trailers,
            Http2Stream stream,
            CancellationToken ct)
        {
            if (trailers == null || trailers.Count == 0 || stream.IsRequestBodyAborted)
                return;

            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (stream.IsRequestBodyAborted)
                    return;

                var trailerHeaderBlock = _hpackEncoder.Encode(trailers);
                await SendHeadersAsync(streamId, trailerHeaderBlock, endStream: true)
                    .ConfigureAwait(false);
                OnRequestEndStreamSent(stream);
            }
            finally
            {
                await ReleaseWriteLockAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// True for a failure of the request body source (opening or reading it) that is the request's own
        /// fault, reported as <see cref="UHttpErrorType.InvalidRequest"/> and never replayed (#1345, as on
        /// HTTP/1.1, #669). Cancellation and already-mapped errors are not; neither is an I/O fault while the
        /// dispatch token is cancelled: a stream that reports the caller's cancellation, the deadline or a
        /// transport dispose as an I/O fault keeps that cause (RawSocketTransport maps it).
        /// </summary>
        private static bool IsBodySourceFault(Exception ex, CancellationToken ct)
        {
            if (ex is OperationCanceledException || ex is UHttpException)
                return false;

            return !(ct.IsCancellationRequested && (ex is IOException || ex is SocketException));
        }

        /// <summary>
        /// Runs the caller's trailer provider (outside <see cref="_writeLock"/>) and returns the
        /// validated, lower-cased trailer fields to send, or null when there are none. Nothing is
        /// HPACK-encoded here.
        /// </summary>
        private static List<(string Name, string Value)> CollectRequestTrailers(
            Func<HttpHeaders> trailerProvider,
            IReadOnlyList<string> withheldTrailers,
            Http2Stream stream)
        {
            if (trailerProvider == null || stream.IsRequestBodyAborted)
                return null;

            HttpHeaders trailers;
            try
            {
                trailers = trailerProvider();
            }
            catch (Exception ex)
            {
                // The caller's code, like the body source: InvalidRequest, never replayed, whatever the
                // connection did meanwhile (ClassifyDispatchFailure keeps Http11RequestException; #1397).
                throw Http11RequestException.FromTrailerProvider(ex);
            }

            if (trailers == null || trailers.Count == 0)
                return null;

            List<(string Name, string Value)> fields = null;
            foreach (var field in trailers.Fields)
            {
                var name = field.Name;
                if (TrailerFieldValidator.IsOmittedRequestTrailer(name, withheldTrailers))
                    continue;

                var lowerName = Http2FieldNames.ToLower(name);
                var values = field.Values;
                for (int i = 0; i < values.Count; i++)
                {
                    ValidateRequestField(name, values[i]);
                    fields ??= new List<(string Name, string Value)>();
                    fields.Add((lowerName, values[i]));
                }
            }

            return fields;
        }

        /// <summary>
        /// Validates the caller's request header fields with the validator shared with HTTP/1.1
        /// (<see cref="HttpFieldValidator"/>); a violation is a non-retryable
        /// <see cref="UHttpErrorType.InvalidRequest"/>.
        /// </summary>
        private static void ValidateRequestFields(HttpHeaders headers)
        {
            try
            {
                HttpFieldValidator.ValidateFields(headers);
            }
            catch (ArgumentException ex)
            {
                throw CreateInvalidFieldException(ex);
            }
        }

        /// <summary>
        /// Validates one request trailer field with the shared validator (RFC 9113 Section 8.2.1).
        /// </summary>
        private static void ValidateRequestField(string name, string value)
        {
            try
            {
                HttpFieldValidator.ValidateField(name, value);
            }
            catch (ArgumentException ex)
            {
                throw CreateInvalidFieldException(ex);
            }
        }

        private static UHttpException CreateInvalidFieldException(ArgumentException ex) =>
            new UHttpException(new UHttpError(UHttpErrorType.InvalidRequest, ex.Message, ex));

        private static readonly Action<object> s_wakeSendWindowWaiters =
            static state => ((Http2Connection)state).WakeSendWindowWaiters();

        /// <summary>
        /// Waits until the send window of <paramref name="stream"/> may have changed: a stream or
        /// connection WINDOW_UPDATE, an INITIAL_WINDOW_SIZE increase, the stream being reset, failed or
        /// abandoned, connection failure, or <paramref name="ct"/>. Returns at once when the window is
        /// already positive or the upload is aborted; callers re-check and loop. A window may be
        /// negative after an INITIAL_WINDOW_SIZE decrease (RFC 9113 Section 6.9.2): that is a wait too.
        /// A sender blocked after the peer's END_STREAM (a complete response, RFC 9113 Section 8.1)
        /// abandons the rest of the body instead of waiting (#710): see
        /// <see cref="AbandonUploadAfterCompleteResponseAsync"/>.
        /// </summary>
        private async ValueTask WaitForSendWindowAsync(int streamId, Http2Stream stream, CancellationToken ct)
        {
            // Take the signal BEFORE re-reading the state. Every waker publishes its state change first
            // and then swaps the signal out, so a change after this point completes this very signal.
            var signal = Volatile.Read(ref _sendWindowSignal);
            if (signal == null)
            {
                var created = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                signal = Interlocked.CompareExchange(ref _sendWindowSignal, created, null) ?? created;
            }

            ct.ThrowIfCancellationRequested();
            ThrowIfConnectionClosedForSend();
            if (stream.IsRequestBodyAborted ||
                Math.Min(Interlocked.CompareExchange(ref _connectionSendWindow, 0, 0), SendableStreamWindow(stream)) > 0)
            {
                return;
            }

            // Read after the signal was taken: Http2Stream.MarkRemoteClosed publishes the flag and then
            // wakes, so an END_STREAM arriving after this read completes the signal awaited below.
            if (stream.IsRemoteClosed)
            {
                await AbandonUploadAfterCompleteResponseAsync(streamId, stream).ConfigureAwait(false);
                return;
            }

            // A non-cancelable token registers nothing; a cancelled one wakes every waiter once, and
            // the others simply re-check and wait again.
            using (ct.Register(s_wakeSendWindowWaiters, this))
            {
                await signal.Task.ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            ThrowIfConnectionClosedForSend();
        }

        /// <summary>
        /// Ends the upload of a stream whose response is complete (the peer's END_STREAM was received)
        /// while the sender is blocked on flow control (#710). RFC 9113 Section 8.1: a response that is
        /// complete before the request does not depend on the rest of the body, and RST_STREAM(NO_ERROR)
        /// ends the stream without error and without discarding that response. Without this the sender
        /// waits for a WINDOW_UPDATE a server that stopped reading never sends, until the request
        /// deadline. A peer that keeps granting window still gets the whole body: only a sender with no
        /// window left stops. The abandon marks the request body aborted, so the caller's loop exits and
        /// nothing else is written for the stream; <see cref="Http2Stream.MarkLocalAbandoned"/> returns
        /// true only once, so the reset is sent once.
        /// </summary>
        private async Task AbandonUploadAfterCompleteResponseAsync(int streamId, Http2Stream stream)
        {
            if (stream.MarkLocalAbandoned())
                await ResetStreamIfActiveAsync(streamId, stream, Http2ErrorCode.NoError).ConfigureAwait(false);
        }

        private void ThrowIfConnectionClosedForSend()
        {
            // Not _cts.Token: the token source may already be disposed. DispatchAsync maps this
            // exception to a network error because the connection token is cancelled.
            if (_cts.IsCancellationRequested)
                throw new OperationCanceledException("HTTP/2 connection closed while waiting for send window");
        }

        /// <summary>
        /// Wakes every sender blocked in <see cref="WaitForSendWindowAsync"/>. Call after the state
        /// change is published. Cheap when nobody waits; never runs sender code inline.
        /// </summary>
        internal void WakeSendWindowWaiters()
        {
            if (Volatile.Read(ref _sendWindowSignal) == null)
                return;

            Interlocked.Exchange(ref _sendWindowSignal, null)?.TrySetResult(true);
        }

        /// <summary>
        /// The request's <c>:authority</c>: the same authority as the HTTP/1.1 Host header (RFC 9113
        /// Section 8.3.1, #46), computed before a stream slot or id is taken. A caller Host header
        /// overrides the URI authority as it does on HTTP/1.1 (#712) and is then not sent as a field, so
        /// Host and <c>:authority</c> never differ. More than one Host value, a Host value that is not a
        /// <c>uri-host [":" port]</c> authority (empty, userinfo, a character outside RFC 3986 Section 3.2),
        /// or a URI host with no ASCII wire form is a non-retryable
        /// <see cref="UHttpErrorType.InvalidRequest"/>.
        /// </summary>
        private static string BuildRequestAuthority(UHttpRequest request)
        {
            var headers = request.Headers;
            if (headers.Contains("Host"))
            {
                var values = headers.GetFieldValues("Host");
                if (values.Count > 1)
                {
                    // As on HTTP/1.1 (RFC 9112 Section 3.2, #669): one Host, so one :authority.
                    throw CreateInvalidRequestException(
                        "The request carries " + values.Count.ToString(CultureInfo.InvariantCulture) +
                        " Host header values; HTTP/2 carries exactly one :authority.");
                }

                if (values.Count == 1)
                {
                    var host = values[0];
                    if (!IsValidAuthorityOverride(host))
                    {
                        // The value itself is not echoed: it is caller data and may carry credentials.
                        throw CreateInvalidRequestException(
                            "The Host header value is not a valid HTTP/2 :authority (uri-host [\":\" port], " +
                            "without userinfo; RFC 9113 Section 8.3.1).");
                    }

                    return host;
                }
            }

            try
            {
                return HttpAuthority.FromUri(request.Uri);
            }
            catch (HttpFieldValidationException ex)
            {
                throw CreateInvalidFieldException(ex);
            }
        }

        /// <summary>
        /// True when <paramref name="value"/> can be sent as <c>:authority</c>: non-empty and made only of
        /// RFC 3986 Section 3.2 authority characters (unreserved, pct-encoded, sub-delims, ':', '[', ']'),
        /// without '@': RFC 9113 Section 8.3.1 forbids userinfo for "http" and "https".
        /// </summary>
        private static bool IsValidAuthorityOverride(string value)
        {
            if (string.IsNullOrEmpty(value))
                return false;

            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                bool allowed =
                    (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') ||
                    c == '-' || c == '.' || c == '_' || c == '~' || c == '%' ||
                    c == '!' || c == '$' || c == '&' || c == '\'' || c == '(' || c == ')' ||
                    c == '*' || c == '+' || c == ',' || c == ';' || c == '=' ||
                    c == ':' || c == '[' || c == ']';
                if (!allowed)
                    return false;
            }

            return true;
        }

        private static UHttpException CreateInvalidRequestException(string message) =>
            new UHttpException(new UHttpError(UHttpErrorType.InvalidRequest, message));

        // RFC 9113 Section 8.2.2: the connection-specific fields are never sent; the list is shared with the
        // response side (#701). "host" is not sent as a field either: a caller value already went into
        // :authority (BuildRequestAuthority).
        internal static bool IsHttp2ForbiddenHeader(string name)
        {
            return ResponseFieldValidator.IsConnectionSpecificField(name)
                || string.Equals(name, "host", StringComparison.OrdinalIgnoreCase);
        }
    }
}
