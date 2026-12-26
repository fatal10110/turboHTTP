using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Transport.Http2
{
    internal partial class Http2Connection
    {
        // Read-loop owned: a stream reset decided on the synchronous header-block path. ReadLoopAsync
        // writes it right after the frame is handled, so the reset keeps frame order and the header
        // path keeps its synchronous shape (one field block concerns exactly one stream).
        private int _pendingResetStreamId;
        private Http2ErrorCode _pendingResetCode;

        // Read-loop owned: set once the server connection preface (a non-ACK SETTINGS frame, RFC 9113
        // Section 3.4) has been received. Any other first frame is a connection PROTOCOL_ERROR.
        private bool _serverPrefaceReceived;

        // Read-loop owned: the highest stream id a PUSH_PROMISE reserved (server ids are even). Even ids
        // above it were never opened or reserved, so they are idle (RFC 9113 Section 5.1.1).
        private int _highestPromisedStreamId;

        // Read-loop owned: the client stream ids the peer closed with END_STREAM (RFC 9113 Section 5.1,
        // #696). A DATA or HEADERS frame on such an id after it left the active map is a connection
        // error STREAM_CLOSED; ids that fell out of the bounded window keep the tolerated reset.
        private readonly RemoteEndedStreamWindow _remoteEndedStreams = new RemoteEndedStreamWindow();

        // --- Read Loop ---

        private async Task ReadLoopAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    // Inbound frames are bounded by what WE advertised, and only once the peer has
                    // acknowledged it (_inboundMaxFrameSize, RFC 9113 Sections 4.2 and 6.5.3).
                    // _remoteSettings.MaxFrameSize is what the PEER is willing to receive.
                    Http2FrameReadLease frameLease;
                    while (!_codec.TryReadFrame(_inboundMaxFrameSize, out frameLease))
                        _codec.CompleteRead(await _codec.ReadMoreAsync(ct).ConfigureAwait(false));

                    using (frameLease)
                    {
                        var frame = frameLease.Frame;

                        // Any inbound frame proves the peer is alive (see RunLivenessCycleAsync).
                        Interlocked.Increment(ref _inboundFrameCount);
                        if (_reuseProbeIdleTicks != 0)
                            RecordInboundActivity();

                        if (!_serverPrefaceReceived)
                        {
                            // RFC 9113 Section 3.4: the server preface is a (possibly empty) SETTINGS frame
                            // and MUST be the first frame the server sends; a SETTINGS ACK is not a preface.
                            if (frame.Type != Http2FrameType.Settings || frame.HasFlag(Http2FrameFlags.Ack))
                            {
                                throw new Http2ProtocolException(Http2ErrorCode.ProtocolError,
                                    frame.Type == Http2FrameType.Settings
                                        ? "Server connection preface must be SETTINGS, got SETTINGS ACK"
                                        : $"Server connection preface must be SETTINGS, got {frame.Type}");
                            }

                            _serverPrefaceReceived = true;
                        }

                        if (_continuationStreamId != 0 && frame.Type != Http2FrameType.Continuation)
                        {
                            throw new Http2ProtocolException(Http2ErrorCode.ProtocolError,
                                $"Expected CONTINUATION for stream {_continuationStreamId}, got {frame.Type}");
                        }

                        ThrowIfFrameOnIdleStream(frame);

                        switch (frame.Type)
                        {
                            case Http2FrameType.Data: HandleDataFrame(frame, frameLease); break;
                            case Http2FrameType.Headers: HandleHeadersFrame(frame); break;
                            case Http2FrameType.Continuation: HandleContinuationFrame(frame); break;
                            case Http2FrameType.Settings: HandleSettingsFrame(frame); break;
                            case Http2FrameType.Ping: HandlePingFrame(frame); break;
                            case Http2FrameType.GoAway: HandleGoAwayFrame(frame); break;
                            case Http2FrameType.WindowUpdate: HandleWindowUpdateFrame(frame); break;
                            case Http2FrameType.RstStream: HandleRstStreamFrame(frame); break;
                            case Http2FrameType.PushPromise: RejectPushPromise(frame); break;
                            case Http2FrameType.Priority: HandlePriorityFrame(frame); break;
                        }

                        if (_pendingResetStreamId != 0)
                            FlushPendingStreamReset();
                    }
                }
            }
            catch (IOException) when (ct.IsCancellationRequested)
            {
                // Expected: connection closed during shutdown
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The read observed the connection token. Only FailAllStreams and Dispose cancel it, and
                // both fail the active streams themselves with the cause (Dispose: ObjectDisposedException).
                // Failing them here with the cancellation raced that and replaced the cause (#1296).
            }
            catch (HpackDecodingException hdex)
            {
                // RFC 9113 Section 4.3: HPACK decoding error is a connection error
                // of type COMPRESSION_ERROR. Send GOAWAY before failing streams.
                var pex = new Http2ProtocolException(Http2ErrorCode.CompressionError,
                    hdex.Message);
                try
                {
                    await SendGoAwayAsync(Http2ErrorCode.CompressionError).ConfigureAwait(false);
                }
                catch { /* best effort */ }
                FailAllStreams(pex);
            }
            catch (Http2ProtocolException pex)
            {
                // Send GOAWAY with the appropriate error code before failing streams
                try
                {
                    await SendGoAwayAsync(pex.ErrorCode).ConfigureAwait(false);
                }
                catch { /* best effort */ }
                FailAllStreams(pex);
            }
            catch (Exception ex)
            {
                FailAllStreams(ex);
            }
            finally
            {
                ReleaseHeaderBlockBuffer();
                _codec.ReleaseReadBuffer();
            }
        }

        // --- Frame Handlers ---

        /// <summary>
        /// RFC 9113 Section 5.1: a frame other than HEADERS or PRIORITY on an idle stream is a connection
        /// error of type PROTOCOL_ERROR. For a client every server HEADERS on an idle id is one as well: the
        /// server never opens odd ids, and an even id it may use only after reserving it with PUSH_PROMISE
        /// (Section 5.1.1, "an unexpected stream identifier"). Closed streams (opened, then completed or
        /// reset) are not idle and keep the closed-state handling of each frame handler.
        /// </summary>
        private void ThrowIfFrameOnIdleStream(Http2Frame frame)
        {
            switch (frame.Type)
            {
                case Http2FrameType.Data:
                case Http2FrameType.Headers:
                case Http2FrameType.RstStream:
                case Http2FrameType.WindowUpdate:
                case Http2FrameType.PushPromise:
                    break;
                default:
                    // PRIORITY is allowed on idle streams; SETTINGS, PING and GOAWAY are stream-0 frames;
                    // CONTINUATION is bound to the open field block; unknown types are ignored (Section 5.5).
                    return;
            }

            // Stream 0 is rejected by each handler with its own message.
            int streamId = frame.StreamId;
            if (streamId != 0 && IsIdleStreamId(streamId))
            {
                throw new Http2ProtocolException(Http2ErrorCode.ProtocolError,
                    $"{frame.Type} frame on idle stream {streamId}");
            }
        }

        private bool IsIdleStreamId(int streamId)
        {
            // Even (server) ids: idle above the highest PUSH_PROMISE reservation. Odd (client) ids: idle from
            // the next id to allocate on. Allocation and stream registration happen before HEADERS reach
            // the wire, so a frame the server sends about a stream we opened always sees a larger value.
            return (streamId & 1) == 0
                ? streamId > _highestPromisedStreamId
                : streamId >= Volatile.Read(ref _nextStreamId);
        }

        // The body source may take the payload buffer over from the lease (#724): frame.Payload is not read
        // after TryAppendResponseData.
        private void HandleDataFrame(Http2Frame frame, Http2FrameReadLease frameLease)
        {
            if (frame.StreamId == 0)
                throw new Http2ProtocolException(Http2ErrorCode.ProtocolError,
                    "DATA frame on stream 0");

            // RFC 9113 Section 6.1: the entire DATA frame payload including
            // padding is included in flow control. Use frame.Length, not stripped payload length.
            int flowControlledLength = frame.Length;

            // Handle padding — strip for body consumption but use frame.Length for window accounting
            int dataOffset = 0;
            int dataLength = flowControlledLength;
            if (frame.HasFlag(Http2FrameFlags.Padded))
            {
                if (frame.Length < 1)
                    throw new Http2ProtocolException(Http2ErrorCode.ProtocolError,
                        "DATA frame too short for padding");
                int padLength = frame.Payload[0];
                if (padLength >= frame.Length)
                    throw new Http2ProtocolException(Http2ErrorCode.ProtocolError,
                        "DATA padding length exceeds frame");
                dataOffset = 1;
                dataLength = frame.Length - 1 - padLength;
            }

            // Validate connection-level flow control (uses full frame length including padding)
            int connectionRecvWindow = Interlocked.CompareExchange(ref _connectionRecvWindow, 0, 0);
            if (flowControlledLength > connectionRecvWindow)
                throw new Http2ProtocolException(Http2ErrorCode.FlowControlError,
                    "DATA exceeds connection receive window");

            if (!TryAcquireActiveStream(frame.StreamId, out var stream))
            {
                // RFC 9113 Section 5.1: the peer closed this stream with END_STREAM, so it cannot have
                // DATA in flight on it (our own reset does not excuse that).
                if (_remoteEndedStreams.Contains(frame.StreamId))
                    throw new Http2ProtocolException(Http2ErrorCode.StreamClosed,
                        $"DATA received on stream {frame.StreamId} after END_STREAM");

                // Post-reset DATA still counts against the connection window.
                Interlocked.Add(ref _connectionRecvWindow, -flowControlledLength);
                QueueConnectionWindowUpdateIfNeeded();

                if (!IsRecentlyResetStream(frame.StreamId))
                    QueueRstStream(frame.StreamId, Http2ErrorCode.StreamClosed);
                return;
            }

            // The lease keeps the stream from being returned to the pool (and re-rented by another
            // request) while this frame mutates it.
            try
            {
                // RFC 9113 Section 5.1: DATA after the peer's END_STREAM (half-closed remote while the request
                // body is still being sent) is a stream error of type STREAM_CLOSED.
                if (stream.IsRemoteClosed)
                {
                    RejectDataAndResetStream(stream, flowControlledLength, RejectedDataDebit.Connection,
                        Http2ErrorCode.StreamClosed, RejectedDataFault.Stream,
                        new Http2ProtocolException(Http2ErrorCode.StreamClosed,
                            $"DATA received after END_STREAM on stream {frame.StreamId}"));
                    return;
                }

                // RFC 9113 Section 8.1: a response MUST start with HEADERS.
                // DATA before HEADERS is a protocol error — send RST_STREAM.
                if (!stream.HeadersReceived)
                {
                    RejectDataAndResetStream(stream, flowControlledLength, RejectedDataDebit.Connection,
                        Http2ErrorCode.ProtocolError, RejectedDataFault.Stream,
                        new Http2ProtocolException(Http2ErrorCode.ProtocolError,
                            $"DATA received before HEADERS on stream {frame.StreamId}"));
                    return;
                }

                // Validate stream-level flow control (RFC 9113 Section 6.9.1)
                if (flowControlledLength > stream.RecvWindowSize)
                    throw new Http2ProtocolException(Http2ErrorCode.FlowControlError,
                        $"DATA exceeds stream {frame.StreamId} receive window");

                // Opt-in hard cap for every HTTP/2 response (Http2Options.MaxResponseBodySize, 0 = none).
                // Buffered responses are capped where they accumulate (UHttpClientOptions.MaxBufferedResponseBodySize).
                long maxBodySize = _localSettings.MaxResponseBodySize;
                if (maxBodySize > 0 && stream.ResponseBodyLength + dataLength > maxBodySize)
                {
                    // A local limit, not a network failure: LimitExceeded is never retried (#1442),
                    // as on HTTP/1.1 and for buffered bodies.
                    RejectDataAndResetStream(stream, flowControlledLength, RejectedDataDebit.ConnectionAndStream,
                        Http2ErrorCode.Cancel, RejectedDataFault.ResponseBody,
                        new UHttpException(new UHttpError(UHttpErrorType.LimitExceeded,
                            $"Response body exceeds maximum size limit ({maxBodySize} bytes)")));
                    return;
                }

                // RFC 9113 Section 8.1.1: more DATA than the content-length is a malformed response.
                long expectedBodyLength = stream.ExpectedResponseBodyLength;
                if (expectedBodyLength >= 0 && stream.ResponseBodyLength + dataLength > expectedBodyLength)
                {
                    RejectDataAndResetStream(stream, flowControlledLength, RejectedDataDebit.ConnectionAndStream,
                        Http2ErrorCode.ProtocolError, RejectedDataFault.Stream,
                        MalformedResponseError($"DATA exceeds content-length {expectedBodyLength}"));
                    return;
                }

                // Decrement recv windows (both connection and stream, using full frame length)
                Interlocked.Add(ref _connectionRecvWindow, -flowControlledLength);
                stream.AdjustRecvWindowSize(-flowControlledLength);

                Http2ResponseBodyEnqueueResult enqueueResult = Http2ResponseBodyEnqueueResult.Accepted;
                if (dataLength > 0)
                {
                    stream.AddResponseBodyBytes(dataLength);
                    enqueueResult = stream.TryAppendResponseData(
                        frame.Payload,
                        dataOffset,
                        dataLength,
                        flowControlledLength,
                        frameLease);
                }
                else
                {
                    // RFC 9113 Section 10.5: empty DATA frames without END_STREAM count toward the same
                    // tiny-frame bound as 1-byte payloads, so an empty-frame flood is reset too (#723).
                    if (!frame.HasFlag(Http2FrameFlags.EndStream))
                    {
                        enqueueResult = stream.ResponseBodySource?.OnEmptyDataFrame()
                                        ?? Http2ResponseBodyEnqueueResult.Accepted;
                    }

                    // Padding alone is flow-controlled too (RFC 9113 Section 6.1) and is consumed right here.
                    if (enqueueResult == Http2ResponseBodyEnqueueResult.Accepted)
                        OnStreamBytesConsumed(stream, frame.StreamId, flowControlledLength);
                }

                QueueConnectionWindowUpdateIfNeeded();

                if (enqueueResult == Http2ResponseBodyEnqueueResult.BufferFull)
                {
                    RejectDataAndResetStream(stream, flowControlledLength, RejectedDataDebit.None,
                        Http2ErrorCode.Cancel, RejectedDataFault.ResponseBody,
                        new UHttpException(new UHttpError(
                            UHttpErrorType.NetworkError,
                            $"HTTP/2 response body exceeded the per-stream receive buffer ({PerStreamReceiveBufferBytes} bytes).")));
                    return;
                }

                if (enqueueResult == Http2ResponseBodyEnqueueResult.TooManySmallFrames)
                {
                    // RFC 9113 Section 10.5: a flood of tiny DATA frames the reader is not consuming is
                    // abusive; only this stream is reset, with ENHANCE_YOUR_CALM (#723).
                    RejectDataAndResetStream(stream, flowControlledLength, RejectedDataDebit.None,
                        Http2ErrorCode.EnhanceYourCalm, RejectedDataFault.ResponseBody,
                        new UHttpException(new UHttpError(
                            UHttpErrorType.NetworkError,
                            $"HTTP/2 peer sent more than {Http2ResponseBodySource.MaxUnconsumedTinyDataFrames} tiny DATA frames that were not yet read; the stream was reset (ENHANCE_YOUR_CALM).")));
                    return;
                }

                if (enqueueResult == Http2ResponseBodyEnqueueResult.Aborted)
                {
                    // The consumer abandoned the body. Whoever removes the stream first resets it: here, or
                    // the body source's cleanup (AbortStreamFromBodySourceAsync).
                    if (TrackAndRemoveActiveStreamForReset(frame.StreamId, stream))
                        QueueRstStream(frame.StreamId, Http2ErrorCode.Cancel);
                    return;
                }

                // END_STREAM handling
                if (frame.HasFlag(Http2FrameFlags.EndStream))
                {
                    // RFC 9113 Section 8.1.1: fewer DATA bytes than the content-length is malformed.
                    if (expectedBodyLength >= 0 && stream.ResponseBodyLength != expectedBodyLength)
                    {
                        RejectDataAndResetStream(stream, flowControlledLength, RejectedDataDebit.None,
                            Http2ErrorCode.ProtocolError, RejectedDataFault.Stream,
                            MalformedResponseError(
                                $"DATA total {stream.ResponseBodyLength} does not match content-length {expectedBodyLength}"));
                        return;
                    }

                    // Leave the active map before the body completes: when the request side is already closed, a
                    // reader that saw the end never finds the stream still registered. While the uploader is
                    // still inside its END_STREAM write, it removes the stream afterwards (OnRequestEndStreamSent).
                    _remoteEndedStreams.Record(frame.StreamId);
                    bool closedBoth = stream.MarkRemoteClosed(out bool resetNoError);
                    bool removed = closedBoth && RemoveActiveStream(frame.StreamId, stream);
                    stream.CompleteResponseBody();
                    if (removed && resetNoError)
                    {
                        TrackRecentlyResetStream(frame.StreamId);
                        QueueRstStream(frame.StreamId, Http2ErrorCode.NoError);
                    }
                }
            }
            finally
            {
                stream.ReleaseLease();
            }
        }

        /// <summary>
        /// Looks up an active stream and takes a lease on it (see <see cref="Http2Stream.TryAcquireLease"/>).
        /// The caller releases it with <see cref="Http2Stream.ReleaseLease"/>.
        /// </summary>
        private bool TryAcquireActiveStream(int streamId, out Http2Stream stream)
        {
            if (_activeStreams.TryGetValue(streamId, out stream) && stream.TryAcquireLease(streamId, this))
                return true;

            stream = null;
            return false;
        }

        /// <summary>How <see cref="RejectDataAndResetStream"/> accounts the rejected frame's length.</summary>
        private enum RejectedDataDebit
        {
            /// <summary>Already debited from both windows: the frame reached the body source.</summary>
            None,

            /// <summary>Connection window only: rejected before the stream window was checked.</summary>
            Connection,

            /// <summary>Connection and stream windows.</summary>
            ConnectionAndStream,
        }

        /// <summary>How <see cref="RejectDataAndResetStream"/> reports the rejection to the stream's owner.</summary>
        private enum RejectedDataFault
        {
            /// <summary><see cref="Http2Stream.Fail"/>: the request, or the response body once it started.</summary>
            Stream,

            /// <summary><see cref="Http2Stream.FaultResponseBody"/>: the response body only.</summary>
            ResponseBody,
        }

        /// <summary>
        /// The one reject-DATA-and-reset sequence of <see cref="HandleDataFrame"/> (#695). The rejected
        /// frame still counts against flow control (RFC 9113 Section 6.9), so its length is debited as
        /// <paramref name="debit"/> says and a connection WINDOW_UPDATE is queued when one is due. Only the
        /// caller that removes the stream from the active map fails it with <paramref name="error"/> and
        /// resets it with <paramref name="resetCode"/>, so a stream is never reset twice.
        /// </summary>
        private void RejectDataAndResetStream(
            Http2Stream stream,
            int flowControlledLength,
            RejectedDataDebit debit,
            Http2ErrorCode resetCode,
            RejectedDataFault fault,
            Exception error)
        {
            if (debit != RejectedDataDebit.None)
            {
                Interlocked.Add(ref _connectionRecvWindow, -flowControlledLength);
                if (debit == RejectedDataDebit.ConnectionAndStream)
                    stream.AdjustRecvWindowSize(-flowControlledLength);
                QueueConnectionWindowUpdateIfNeeded();
            }

            int streamId = stream.StreamId;
            if (!RemoveActiveStream(streamId, stream))
                return;

            if (fault == RejectedDataFault.ResponseBody)
                stream.FaultResponseBody(error);
            else
                stream.Fail(error);
            TrackRecentlyResetStream(streamId);
            QueueRstStream(streamId, resetCode);
        }

        /// <summary>
        /// Header-path counterpart of <see cref="RejectDataAndResetStream"/>: the stream is
        /// failed now (which stops its upload before the reset is written) and the RST_STREAM is queued
        /// for <see cref="FlushPendingStreamReset"/>.
        /// </summary>
        private void RejectMalformedResponse(Http2Stream stream, string reason) =>
            RejectResponse(stream, MalformedResponseError(reason));

        /// <summary>
        /// Refuses a response over a local limit: <see cref="RejectMalformedResponse"/>'s sequence and reset
        /// code (RFC 9113 Section 10.5.1: a field section over the advertised size may be treated as
        /// malformed), but the caller sees a <see cref="UHttpErrorType.LimitExceeded"/>, which is never
        /// retried, as on HTTP/1.1 (#1729).
        /// </summary>
        private void RejectOverLimitResponse(Http2Stream stream, string reason) =>
            RejectResponse(stream, OverLimitError(reason));

        private static UHttpException OverLimitError(string reason) =>
            new UHttpException(new UHttpError(
                UHttpErrorType.LimitExceeded, "HTTP/2 response exceeds a client limit: " + reason));

        private void RejectResponse(Http2Stream stream, Exception error)
        {
            int streamId = stream.StreamId;
            bool removed = RemoveActiveStream(streamId, stream);
            stream.Fail(error);
            if (removed)
                QueueStreamReset(streamId, Http2ErrorCode.ProtocolError);
        }

        /// <summary>
        /// The cause of a malformed-response failure: the stream error of type PROTOCOL_ERROR the client
        /// resets the stream with (RFC 9113 Section 8.1.1). <see cref="Http2Stream.Fail"/> surfaces it as a
        /// <see cref="UHttpErrorType.NetworkError"/> with the same message and this exception as its cause,
        /// on the request and on a started response body alike (#1247).
        /// </summary>
        private static Http2ProtocolException MalformedResponseError(string reason) =>
            new Http2ProtocolException(Http2ErrorCode.ProtocolError, "Malformed HTTP/2 response: " + reason);

        /// <summary>
        /// Discards an early 417 whose request is repeated without <c>Expect</c> (#391). The client may
        /// discard a response at its discretion (RFC 9113 Section 8.1): the stream leaves the active map
        /// before any body source exists, so DATA still in flight takes the post-reset path of
        /// <see cref="HandleDataFrame"/>, which only accounts it to the connection window (Section 6.9).
        /// RST_STREAM is NO_ERROR after a complete 417 and CANCEL otherwise. It is queued before the
        /// dispatch resumes, so that it goes out ahead of the repeat's HEADERS and the peer does not count
        /// both streams against its MAX_CONCURRENT_STREAMS (Section 5.1.2).
        /// </summary>
        private void EndStreamForExpectationFailedRetry(Http2Stream stream, bool endStream)
        {
            int streamId = stream.StreamId;
            if (endStream)
                _remoteEndedStreams.Record(streamId);

            try
            {
                // False when a request cancellation already removed the stream: it sends the reset.
                if (TrackAndRemoveActiveStreamForReset(streamId, stream))
                    QueueRstStream(streamId, endStream ? Http2ErrorCode.NoError : Http2ErrorCode.Cancel);
            }
            finally
            {
                // Also when the control-frame queue is full: the removed stream is out of reach of the
                // connection failure that follows.
                stream.CompleteWithExpectationFailedRetry();
            }
        }

        private void QueueStreamReset(int streamId, Http2ErrorCode errorCode)
        {
            TrackRecentlyResetStream(streamId);
            _pendingResetStreamId = streamId;
            _pendingResetCode = errorCode;
        }

        private void FlushPendingStreamReset()
        {
            int streamId = _pendingResetStreamId;
            _pendingResetStreamId = 0;
            QueueRstStream(streamId, _pendingResetCode);
        }

        private void HandleHeadersFrame(Http2Frame frame)
        {
            if (frame.StreamId == 0)
                throw new Http2ProtocolException(Http2ErrorCode.ProtocolError,
                    "HEADERS frame on stream 0");

            int payloadStart = 0;
            int payloadLength = frame.Length;

            // Handle padding
            if (frame.HasFlag(Http2FrameFlags.Padded))
            {
                if (frame.Length < 1)
                    throw new Http2ProtocolException(Http2ErrorCode.ProtocolError,
                        "HEADERS frame too short for padding");
                int padLength = frame.Payload[0];
                payloadStart = 1;
                payloadLength -= (1 + padLength);
                if (payloadLength < 0)
                    throw new Http2ProtocolException(Http2ErrorCode.ProtocolError,
                        "HEADERS padding length exceeds frame");
            }

            // Handle priority
            if (frame.HasFlag(Http2FrameFlags.HasPriority))
            {
                if (payloadLength < 5)
                    throw new Http2ProtocolException(Http2ErrorCode.ProtocolError,
                        "HEADERS frame too short for priority");
                payloadStart += 5;
                payloadLength -= 5;
            }

            BeginHeaderBlock(frame, payloadStart, payloadLength,
                endStream: frame.HasFlag(Http2FrameFlags.EndStream), isPushPromise: false);
        }

        /// <summary>
        /// Starts a field block carried by HEADERS or PUSH_PROMISE. The block is accumulated and
        /// decoded whether or not its stream is still active (RFC 9113 Section 4.3): skipping it would
        /// desynchronize the HPACK dynamic table for every later stream on the connection.
        /// </summary>
        private void BeginHeaderBlock(Http2Frame frame, int offset, int length, bool endStream, bool isPushPromise)
        {
            if (frame.HasFlag(Http2FrameFlags.EndHeaders))
            {
                // Single-frame block: decode straight from the frame payload, no copy.
                CompleteHeaderBlock(frame.StreamId, frame.Payload, offset, length, endStream, isPushPromise);
                return;
            }

            if (length > HeaderBlockByteLimit)
                throw HeaderBlockTooLarge(frame.StreamId, isPushPromise, length);

            EnsureHeaderBlockCapacity(length);
            if (length > 0)
                Buffer.BlockCopy(frame.Payload, offset, _headerBlockBuffer, 0, length);
            _headerBlockLength = length;
            _headerBlockContinuationCount = 0;
            _headerBlockEndStream = endStream;
            _headerBlockIsPushPromise = isPushPromise;
            _continuationStreamId = frame.StreamId;
        }

        private void HandleContinuationFrame(Http2Frame frame)
        {
            if (_continuationStreamId == 0)
                throw new Http2ProtocolException(Http2ErrorCode.ProtocolError,
                    "Unexpected CONTINUATION frame");

            if (_continuationStreamId != frame.StreamId)
                throw new Http2ProtocolException(Http2ErrorCode.ProtocolError,
                    $"CONTINUATION for wrong stream (expected {_continuationStreamId}, got {frame.StreamId})");

            // RFC 9113 Section 10.5.1: bound the frame count (zero-length frames included) and the
            // accumulated bytes before buffering anything.
            if (++_headerBlockContinuationCount > ContinuationFrameLimit)
                throw OverLimitHeaderBlock(frame.StreamId, _headerBlockIsPushPromise, Http2ErrorCode.EnhanceYourCalm,
                    $"Header block exceeds {ContinuationFrameLimit} CONTINUATION frames");

            int newLength = _headerBlockLength + frame.Length;
            if (newLength > HeaderBlockByteLimit)
                throw HeaderBlockTooLarge(frame.StreamId, _headerBlockIsPushPromise, newLength);

            EnsureHeaderBlockCapacity(newLength);
            if (frame.Length > 0)
                Buffer.BlockCopy(frame.Payload, 0, _headerBlockBuffer, _headerBlockLength, frame.Length);
            _headerBlockLength = newLength;

            if (frame.HasFlag(Http2FrameFlags.EndHeaders))
            {
                int streamId = _continuationStreamId;
                _continuationStreamId = 0;
                try
                {
                    CompleteHeaderBlock(streamId, _headerBlockBuffer, 0, _headerBlockLength,
                        _headerBlockEndStream, _headerBlockIsPushPromise);
                }
                finally
                {
                    ReleaseHeaderBlockBuffer();
                }
            }
        }

        /// <summary>
        /// Decodes a complete field block (always, to keep the HPACK table in order, RFC 7541
        /// Section 2.2), then routes the field list to its stream if it is still active, or discards it.
        /// PUSH_PROMISE blocks are always discarded: the promised stream is refused.
        /// </summary>
        private void CompleteHeaderBlock(int streamId, byte[] block, int offset, int count, bool endStream, bool isPushPromise)
        {
            try
            {
                _hpackDecoder.Decode(block ?? Array.Empty<byte>(), offset, count, _decodedHeaderScratch);
            }
            catch (HpackDecodedSizeException ex)
            {
                // Decoding stopped inside the block, so the HPACK table is out of sync: COMPRESSION_ERROR,
                // as for a malformed block (RFC 9113 Section 4.3), but this one is over a client limit.
                throw OverLimitHeaderBlock(streamId, isPushPromise, Http2ErrorCode.CompressionError, ex.Message);
            }

            if (isPushPromise || !TryAcquireActiveStream(streamId, out var stream))
            {
                _decodedHeaderScratch.Clear();

                // RFC 9113 Section 5.1: a field block on a stream the peer closed with END_STREAM is a
                // connection error STREAM_CLOSED (decoded first, as above).
                if (!isPushPromise && _remoteEndedStreams.Contains(streamId))
                    throw new Http2ProtocolException(Http2ErrorCode.StreamClosed,
                        $"HEADERS received on stream {streamId} after END_STREAM");

                return;
            }

            try
            {
                // RFC 9113 Section 5.1: a field block after the peer's END_STREAM (half-closed remote while
                // the request body is still being sent) is a stream error of type STREAM_CLOSED. The block
                // is already decoded, so the HPACK table stays in order.
                if (stream.IsRemoteClosed)
                {
                    _decodedHeaderScratch.Clear();
                    if (RemoveActiveStream(streamId, stream))
                    {
                        stream.Fail(new Http2ProtocolException(Http2ErrorCode.StreamClosed,
                            $"HEADERS received after END_STREAM on stream {streamId}"));
                        QueueStreamReset(streamId, Http2ErrorCode.StreamClosed);
                    }

                    return;
                }

                ApplyDecodedHeaders(stream, isTrailingHeaders: stream.HeadersReceived, endStream: endStream);
            }
            finally
            {
                stream.ReleaseLease();
            }
        }

        // Encoded block cap: the hard header block limit (at least the advertised header list size),
        // never below one full frame so a single-frame block that is accepted is also accepted when split.
        // Huffman codes can expand a field past its list size (RFC 7541 Appendix B); such a block is a
        // connection error, which RFC 9113 Section 10.5.1 allows.
        private int HeaderBlockByteLimit => Math.Max(_inboundMaxFrameSize, _maxHeaderBlockBytes);

        // CONTINUATION count cap: 128, or more when the byte limit needs more full-size frames.
        private int ContinuationFrameLimit =>
            Math.Max(MaxContinuationFramesPerHeaderBlock, HeaderBlockByteLimit / _inboundMaxFrameSize + 1);

        private Http2ProtocolException HeaderBlockTooLarge(int streamId, bool isPushPromise, int length) =>
            OverLimitHeaderBlock(streamId, isPushPromise, Http2ErrorCode.EnhanceYourCalm,
                $"Header block of {length} bytes exceeds limit {HeaderBlockByteLimit}");

        // The response whose header or trailer block went over the hard limit (#1754). Written at most once, by
        // the read loop, just before the connection error that ends it; the error is published last.
        private int _overLimitStreamId;
        private UHttpException _overLimitError;

        /// <summary>
        /// The connection error for a header block over the hard limit. The stream the block belongs to is
        /// recorded first, so that however the connection then fails (this error, or a GOAWAY write that
        /// fails before it), that request gets the never-retried error of
        /// <see cref="RejectOverLimitResponse"/> (it would meet the same limit again) and the other streams
        /// keep the retryable connection failure. A PUSH_PROMISE block is not the response of the stream that
        /// carries it, so it has no such stream.
        /// </summary>
        private Http2ProtocolException OverLimitHeaderBlock(
            int streamId, bool isPushPromise, Http2ErrorCode errorCode, string reason)
        {
            if (!isPushPromise)
            {
                _overLimitStreamId = streamId;
                Volatile.Write(ref _overLimitError, OverLimitError(reason));
            }

            return new Http2ProtocolException(errorCode, reason);
        }

        /// <summary>
        /// The limit error of the response that ended the connection when <paramref name="streamId"/> is its
        /// stream, else null. Any thread.
        /// </summary>
        private UHttpException GetOverLimitError(int streamId)
        {
            var error = Volatile.Read(ref _overLimitError);
            return error != null && _overLimitStreamId == streamId ? error : null;
        }

        private void EnsureHeaderBlockCapacity(int required)
        {
            var current = _headerBlockBuffer;
            if (current != null && current.Length >= required)
                return;

            int grown = Math.Min(HeaderBlockByteLimit, Math.Max(4096, (current?.Length ?? 0) * 2));
            var next = ByteArrayPool.Rent(Math.Max(required, grown));
            if (current != null)
            {
                Buffer.BlockCopy(current, 0, next, 0, _headerBlockLength);
                ByteArrayPool.Return(current);
            }

            _headerBlockBuffer = next;
        }

        private void ReleaseHeaderBlockBuffer()
        {
            var buffer = _headerBlockBuffer;
            _headerBlockBuffer = null;
            _headerBlockLength = 0;
            _headerBlockContinuationCount = 0;
            _headerBlockEndStream = false;
            _headerBlockIsPushPromise = false;
            if (buffer != null)
                ByteArrayPool.Return(buffer);
        }

        /// <summary>Longest peer field-name prefix an error message echoes.</summary>
        private const int MaxEchoedFieldNameLength = 32;

        /// <summary>
        /// Renders a peer-controlled field name for an error message: at most
        /// <see cref="MaxEchoedFieldNameLength"/> characters, each outside visible ASCII replaced by '?',
        /// so the message carries no CR, LF or other control characters and stays bounded.
        /// </summary>
        internal static string DescribePeerFieldName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return string.Empty;

            int length = Math.Min(name.Length, MaxEchoedFieldNameLength);
            var chars = new char[length];
            for (int i = 0; i < length; i++)
            {
                char c = name[i];
                chars[i] = c > ' ' && c <= '~' ? c : '?';
            }

            var shown = new string(chars);
            return name.Length > MaxEchoedFieldNameLength ? shown + "..." : shown;
        }

        /// <summary>
        /// RFC 9113 Section 8.3.2 and RFC 9110 Section 15: <c>:status</c> is exactly three ASCII digits
        /// (100-999), so a sign, whitespace, a leading zero padding ("0200") or more digits are malformed.
        /// </summary>
        internal static bool TryParseStatusCode(string value, out int statusCode)
        {
            statusCode = 0;
            if (value == null || value.Length != 3)
                return false;

            int code = 0;
            for (int i = 0; i < 3; i++)
            {
                char c = value[i];
                if (c < '0' || c > '9')
                    return false;

                code = (code * 10) + (c - '0');
            }

            if (code < 100)
                return false;

            statusCode = code;
            return true;
        }

        private void ApplyDecodedHeaders(Http2Stream stream, bool isTrailingHeaders, bool endStream)
        {
            var decoded = _decodedHeaderScratch;
            try
            {

                // Enforce SETTINGS_MAX_HEADER_LIST_SIZE (RFC 9113 Section 6.5.2).
                // Header list size = sum of (name length + value length + 32) for each header.
                int headerListSize = 0;
                foreach (var (n, v) in decoded)
                {
                    headerListSize += n.Length + v.Length + 32;
                }
                if (headerListSize > _localSettings.MaxHeaderListSize)
                {
                    RejectOverLimitResponse(stream, $"Response header list size {headerListSize} exceeds limit {_localSettings.MaxHeaderListSize}");
                    return;
                }

                var responseHeaders = new HttpHeaders(decoded.Count);
                var statusCode = 0;
                var hasStatus = false;
                var sawRegularField = false;
                foreach (var (name, value) in decoded)
                {
                    if (name == ":status")
                    {
                        if (isTrailingHeaders)
                        {
                            RejectMalformedResponse(stream, "Unexpected :status pseudo-header in trailing headers");
                            return;
                        }

                        // RFC 9113 Section 8.3: pseudo-header fields precede every regular field.
                        if (sawRegularField)
                        {
                            RejectMalformedResponse(stream, "Pseudo-header :status after a regular header field");
                            return;
                        }

                        // RFC 9113 Section 8.3.2: exactly one :status per response header block.
                        if (hasStatus)
                        {
                            RejectMalformedResponse(stream, "Repeated :status pseudo-header");
                            return;
                        }

                        if (!TryParseStatusCode(value, out statusCode))
                        {
                            // The value is peer-controlled (any octets HPACK carried): never echo it.
                            RejectMalformedResponse(stream, "Invalid :status value");
                            return;
                        }

                        hasStatus = true;
                    }
                    else if (!name.StartsWith(":", StringComparison.Ordinal))
                    {
                        sawRegularField = true;
                        // RFC 9113 Section 8.2.1 / 8.2.2: malformed fields are a stream error; a
                        // well-formed prohibited trailer is dropped (RFC 9110 Section 6.5.1).
                        var verdict = ResponseFieldValidator.Validate(name, value, ResponseFieldProtocol.Http2,
                            isTrailingHeaders ? ResponseFieldSection.Trailer : ResponseFieldSection.Header,
                            out var malformed);
                        if (verdict == ResponseFieldVerdict.Reject)
                        {
                            RejectMalformedResponse(stream, malformed);
                            return;
                        }

                        if (verdict == ResponseFieldVerdict.Accept)
                            responseHeaders.Add(name, value);
                    }
                    else if (isTrailingHeaders)
                    {
                        RejectMalformedResponse(stream, "Unexpected pseudo-header in trailing headers: " + DescribePeerFieldName(name));
                        return;
                    }
                    else
                    {
                        RejectMalformedResponse(stream, "Unexpected pseudo-header in response headers: " + DescribePeerFieldName(name));
                        return;
                    }
                }

                if (!isTrailingHeaders && !hasStatus)
                {
                    RejectMalformedResponse(stream, "Missing :status pseudo-header in HTTP/2 response");
                    return;
                }

                if (isTrailingHeaders)
                {
                    if (!endStream)
                    {
                        RejectMalformedResponse(stream, "Trailing HEADERS frame received without END_STREAM flag (RFC 9113 §8.1)");
                        return;
                    }

                    // RFC 9113 Section 8.1.1: the DATA total must equal the content-length.
                    long expectedBodyLength = stream.ExpectedResponseBodyLength;
                    if (expectedBodyLength >= 0 && stream.ResponseBodyLength != expectedBodyLength)
                    {
                        RejectMalformedResponse(stream,
                            $"DATA total {stream.ResponseBodyLength} does not match content-length {expectedBodyLength}");
                        return;
                    }

                    stream.AppendTrailers(responseHeaders);
                    _remoteEndedStreams.Record(stream.StreamId);
                    bool closedBoth = stream.MarkRemoteClosed(out bool resetNoError);
                    bool removed = closedBoth && RemoveActiveStream(stream.StreamId, stream);
                    stream.CompleteResponseBody();
                    if (removed && resetNoError)
                        QueueStreamReset(stream.StreamId, Http2ErrorCode.NoError);
                }
                else
                {
                    if (statusCode >= 100 && statusCode < 200)
                    {
                        // RFC 9113 Section 8.1: an interim response with END_STREAM is malformed.
                        if (endStream)
                        {
                            RejectMalformedResponse(stream,
                                $"interim {statusCode} response carries END_STREAM");
                            return;
                        }

                        // RFC 9113 Section 8.1 sets no limit on interim responses; bound them per
                        // stream with the HTTP/1.1 limit so a peer cannot hold the stream open forever.
                        int interimCount = stream.InterimResponseCount + 1;
                        stream.InterimResponseCount = interimCount;
                        if (interimCount > Http11ResponseParser.Max1xxResponses)
                        {
                            RejectOverLimitResponse(stream, "Too many 1xx interim responses");
                            return;
                        }

                        if (statusCode == 100)
                            stream.SignalExpectContinueContinue();

                        return;
                    }

                    // RFC 9110 Section 8.6, RFC 9113 Section 8.1.1 (#703): an unparsable, overflowing or
                    // conflicting content-length makes the response malformed.
                    if (!TryGetContentLength(responseHeaders, out long? contentLength))
                    {
                        RejectMalformedResponse(stream, "invalid or conflicting content-length");
                        return;
                    }

                    // RFC 9113 Section 8.1.1: a non-zero content-length with no DATA is malformed, unless
                    // the response has no content by definition (RFC 9110 Section 6.4.1).
                    if (endStream && contentLength.HasValue && contentLength.Value > 0 &&
                        !Http2Stream.IsNoContentResponse(stream.Request.Method, statusCode))
                    {
                        RejectMalformedResponse(stream,
                            $"content-length {contentLength.Value} but the response ended without DATA");
                        return;
                    }

                    if (statusCode == 417 && stream.TryClaimExpectationFailedRetry())
                    {
                        EndStreamForExpectationFailedRetry(stream, endStream);
                        return;
                    }

                    // A response that ends here closes the remote side before the handler sees it.
                    if (endStream)
                    {
                        _remoteEndedStreams.Record(stream.StreamId);
                        bool closedBoth = stream.MarkRemoteClosed(out bool resetNoError);
                        if (closedBoth && RemoveActiveStream(stream.StreamId, stream) && resetNoError)
                            QueueStreamReset(stream.StreamId, Http2ErrorCode.NoError);
                    }

                    stream.SignalExpectContinueFinalResponse();

                    // False when a request cancellation or a stream failure already took the outcome
                    // (#728): that path removed the stream and ends it on the wire, nothing is left here.
                    _ = stream.TryStartResponse(
                        statusCode,
                        responseHeaders,
                        contentLength,
                        endStream);
                }
            }
            finally
            {
                decoded.Clear();
            }
        }

        /// <summary>
        /// Reads the response content-length (RFC 9110 Section 8.6). Every field line and every
        /// comma-separated element must be 1*DIGIT (optional whitespace around commas) within the
        /// range of <see cref="long"/>, and all of them equal; otherwise returns false (malformed,
        /// RFC 9113 Section 8.1.1). A valid repeated value is collapsed to one field line.
        /// <paramref name="contentLength"/> is null when the field is absent.
        /// </summary>
        internal static bool TryGetContentLength(HttpHeaders headers, out long? contentLength)
        {
            contentLength = null;
            var values = headers.GetFieldValues("content-length");
            if (values.Count == 0)
                return true;

            long length = -1;
            bool repeated = values.Count > 1;
            for (int v = 0; v < values.Count; v++)
            {
                string value = values[v] ?? string.Empty;
                int i = 0;
                while (true)
                {
                    while (i < value.Length && (value[i] == ' ' || value[i] == '\t'))
                        i++;

                    int start = i;
                    long element = 0;
                    while (i < value.Length && value[i] >= '0' && value[i] <= '9')
                    {
                        int digit = value[i] - '0';
                        if (element > (long.MaxValue - digit) / 10)
                            return false;
                        element = element * 10 + digit;
                        i++;
                    }

                    if (i == start || (length >= 0 && element != length))
                        return false;
                    length = element;

                    while (i < value.Length && (value[i] == ' ' || value[i] == '\t'))
                        i++;
                    if (i == value.Length)
                        break;
                    if (value[i] != ',')
                        return false;
                    repeated = true;
                    i++;
                }
            }

            if (repeated)
                headers.Set("content-length", length.ToString(CultureInfo.InvariantCulture));
            contentLength = length;
            return true;
        }

        /// <summary>
        /// Bounded record of the client stream ids the peer closed with END_STREAM (RFC 9113 Section
        /// 5.1, #696): one bit for each of the latest <see cref="Capacity"/> odd ids at or below the
        /// highest recorded one. Older ids drop out and read as unknown. Owned by the read loop.
        /// </summary>
        internal sealed class RemoteEndedStreamWindow
        {
            internal const int Capacity = 1024;
            private const int SlotMask = Capacity - 1;

            private readonly ulong[] _bits = new ulong[Capacity / 64];

            // Slot of an odd id is id >> 1; -1 = nothing recorded yet.
            private int _highestSlot = -1;

            public void Record(int streamId)
            {
                if (streamId <= 0 || (streamId & 1) == 0)
                    return;

                int slot = streamId >> 1;
                if (slot > _highestSlot)
                {
                    // The window moves up: slots reused by the newly covered ids forget the ids that
                    // dropped out.
                    if (slot - _highestSlot >= Capacity)
                    {
                        Array.Clear(_bits, 0, _bits.Length);
                    }
                    else
                    {
                        for (int s = _highestSlot + 1; s < slot; s++)
                            _bits[(s & SlotMask) >> 6] &= ~(1UL << (s & 63));
                    }

                    _highestSlot = slot;
                }
                else if (_highestSlot - slot >= Capacity)
                {
                    return;
                }

                _bits[(slot & SlotMask) >> 6] |= 1UL << (slot & 63);
            }

            public bool Contains(int streamId)
            {
                if (streamId <= 0 || (streamId & 1) == 0)
                    return false;

                int slot = streamId >> 1;
                if (slot > _highestSlot || _highestSlot - slot >= Capacity)
                    return false;

                return (_bits[(slot & SlotMask) >> 6] & (1UL << (slot & 63))) != 0;
            }
        }

        private void HandleSettingsFrame(Http2Frame frame)
        {
            // Check the stream ID BEFORE the ACK flag: per RFC 9113 Section 6.5, SETTINGS MUST be on
            // stream 0 regardless of ACK.
            if (frame.StreamId != 0)
                throw new Http2ProtocolException(Http2ErrorCode.ProtocolError,
                    "SETTINGS on non-zero stream");

            if (frame.HasFlag(Http2FrameFlags.Ack))
            {
                if (frame.Length != 0)
                    throw new Http2ProtocolException(Http2ErrorCode.FrameSizeError,
                        "SETTINGS ACK with non-zero payload");
                // The client sends one SETTINGS frame, so this ACK covers it: a larger MAX_FRAME_SIZE
                // applies from the next frame on (RFC 9113 Section 6.5.3); frames before it were
                // bounded by the default (Section 4.2).
                _inboundMaxFrameSize = _localSettings.MaxFrameSize;
                // A no-op when a connection failure completed it first.
                _settingsAckSignal.TrySetResult(true);
                return;
            }

            var settings = Http2Settings.ParsePayload(frame.Payload, frame.Length);
            int initialWindowDelta = 0;

            // RFC 9113 Section 6.5.2: a server MUST NOT send ENABLE_PUSH = 1, and a client MUST treat it as
            // a connection error of type PROTOCOL_ERROR. Checked before anything is applied (#726); the
            // local settings object keeps accepting 0 and 1 (Http2Settings.Apply).
            foreach (var (id, value) in settings)
            {
                if (id == Http2SettingId.EnablePush && value == 1)
                    throw new Http2ProtocolException(Http2ErrorCode.ProtocolError,
                        "Server SETTINGS carries ENABLE_PUSH=1");
            }

            // RFC 9113 Section 6.9.2: applying INITIAL_WINDOW_SIZE and adjusting every open stream by the
            // delta is one step with respect to stream creation. DispatchAsync snapshots the initial
            // window and registers the stream under this same monitor, so a new stream gets either the
            // old value plus the delta or the new value, never both or neither. No await in here.
            lock (_streamCreateLock)
            {
                int oldInitialWindowSize = _remoteSettings.InitialWindowSize;

                foreach (var (id, value) in settings)
                {
                    _remoteSettings.Apply(id, value);

                    // RFC 9113 Section 6.5.3 (#704): a lower value applies to senders at once, a higher one
                    // when its ACK is written (ApplyAcknowledgedSettingsLocked). RFC 7541 Section 4.2: every
                    // lower HEADER_TABLE_SIZE value counts toward the smallest size the encoder must signal
                    // before its next block. The encoder clamps it to its local cap (the peer may advertise
                    // up to 2^31-1) and only records the change; it resizes its table inside Encode, under
                    // _writeLock.
                    if (id == Http2SettingId.HeaderTableSize &&
                        _remoteSettings.HeaderTableSize < _sendHeaderTableSize)
                    {
                        _sendHeaderTableSize = _remoteSettings.HeaderTableSize;
                        _hpackEncoder.SetMaxDynamicTableSize(_sendHeaderTableSize);
                    }
                }

                if (_remoteSettings.MaxFrameSize < _sendMaxFrameSize)
                    Volatile.Write(ref _sendMaxFrameSize, _remoteSettings.MaxFrameSize);

                _serverSettingsApplied = true;

                // A lower MAX_CONCURRENT_STREAMS applies to new streams at once (RFC 9113 Section 6.5.2: open
                // streams above it are not closed). A higher one admits queued requests at its ACK: a peer that
                // enforces its settings from the ACK on, as nghttp2 does, ends the connection for a stream
                // above the old limit (#1948).
                if (_remoteSettings.MaxConcurrentStreams < _sendMaxConcurrentStreams)
                    _sendMaxConcurrentStreams = _remoteSettings.MaxConcurrentStreams;

                int newInitialWindowSize = _remoteSettings.InitialWindowSize;
                if (newInitialWindowSize != oldInitialWindowSize)
                {
                    initialWindowDelta = newInitialWindowSize - oldInitialWindowSize;

                    // The windows below follow the peer's value. A decrease applies to senders at once (the
                    // holdback is kept until the ACK sets it exactly); an increase is held back until its ACK.
                    // Published before any window grows: a sender reads the window, then the holdback.
                    if (newInitialWindowSize < _sendInitialWindowSize)
                        _sendInitialWindowSize = newInitialWindowSize;
                    else if (initialWindowDelta > 0)
                        Volatile.Write(ref _initialWindowHoldback, newInitialWindowSize - _sendInitialWindowSize);

                    foreach (var kvp in _activeStreams)
                    {
                        var stream = kvp.Value;
                        if (!stream.TryAcquireLease(kvp.Key, this))
                            continue;

                        try
                        {
                            // A decrease may leave a window negative; senders wait until it is positive
                            // again. Only an overflow past 2^31-1 is a connection FLOW_CONTROL_ERROR.
                            long newWindow = (long)stream.SendWindowSize + initialWindowDelta;
                            if (newWindow > Http2Constants.MaxWindowSize)
                                throw new Http2ProtocolException(Http2ErrorCode.FlowControlError,
                                    "INITIAL_WINDOW_SIZE change causes stream window overflow");
                            stream.AdjustSendWindowSize(initialWindowDelta);
                        }
                        finally
                        {
                            stream.ReleaseLease();
                        }
                    }
                }

                _pendingSettingsAcks.Enqueue(new PendingSettingsAck(
                    _remoteSettings.MaxFrameSize,
                    _remoteSettings.InitialWindowSize,
                    _remoteSettings.HeaderTableSize,
                    _remoteSettings.MaxConcurrentStreams));
            }

            // RFC 9113 Section 6.5.3: acknowledged once applied. Queued, never awaited (#686). Raised values
            // reach senders when the ACK is written, which wakes the senders waiting for window.
            QueueControlFrame(new QueuedControlFrame(Http2FrameType.Settings, Http2FrameFlags.Ack, 0, 0, 0));
        }

        /// <summary>The peer's values after one SETTINGS frame whose ACK is queued (#704).</summary>
        private readonly struct PendingSettingsAck
        {
            public readonly int MaxFrameSize;
            public readonly int InitialWindowSize;
            public readonly int HeaderTableSize;
            public readonly int MaxConcurrentStreams;

            public PendingSettingsAck(
                int maxFrameSize, int initialWindowSize, int headerTableSize, int maxConcurrentStreams)
            {
                MaxFrameSize = maxFrameSize;
                InitialWindowSize = initialWindowSize;
                HeaderTableSize = headerTableSize;
                MaxConcurrentStreams = maxConcurrentStreams;
            }
        }

        /// <summary>
        /// Makes the values of the oldest unacknowledged peer SETTINGS frame usable by senders. Called by
        /// the <see cref="_writeLock"/> holder right before it writes that frame's ACK, so a raised
        /// MAX_FRAME_SIZE, INITIAL_WINDOW_SIZE, HEADER_TABLE_SIZE or MAX_CONCURRENT_STREAMS is used only by
        /// frames after the ACK (RFC 9113 Section 6.5.3; RFC 7541 Section 4.2: the table size update follows
        /// the ACK). A later frame still unacknowledged may have lowered a value again; that lower value stays
        /// in force.
        /// </summary>
        private void ApplyAcknowledgedSettingsLocked()
        {
            bool windowRaised;
            lock (_streamCreateLock)
            {
                if (_pendingSettingsAcks.Count == 0)
                    return;

                var acked = _pendingSettingsAcks.Dequeue();
                int maxFrameSize = acked.MaxFrameSize;
                int initialWindowSize = acked.InitialWindowSize;
                int headerTableSize = acked.HeaderTableSize;
                int maxConcurrentStreams = acked.MaxConcurrentStreams;
                foreach (var later in _pendingSettingsAcks)
                {
                    maxFrameSize = Math.Min(maxFrameSize, later.MaxFrameSize);
                    initialWindowSize = Math.Min(initialWindowSize, later.InitialWindowSize);
                    headerTableSize = Math.Min(headerTableSize, later.HeaderTableSize);
                    maxConcurrentStreams = Math.Min(maxConcurrentStreams, later.MaxConcurrentStreams);
                }

                if (maxFrameSize > _sendMaxFrameSize)
                    Volatile.Write(ref _sendMaxFrameSize, maxFrameSize);

                if (headerTableSize > _sendHeaderTableSize)
                {
                    _sendHeaderTableSize = headerTableSize;
                    _hpackEncoder.SetMaxDynamicTableSize(headerTableSize);
                }

                if (initialWindowSize > _sendInitialWindowSize)
                    _sendInitialWindowSize = initialWindowSize;

                if (maxConcurrentStreams > _sendMaxConcurrentStreams)
                {
                    // The requests admitted here wait for the write lock, so their HEADERS follow the ACK.
                    _sendMaxConcurrentStreams = maxConcurrentStreams;
                    PumpAdmissionWaitersLocked();
                }

                int holdback = _remoteSettings.InitialWindowSize - _sendInitialWindowSize;
                windowRaised = holdback < _initialWindowHoldback;
                // Full fence, not a release store: it pairs with WaitForSendWindowAsync, which CASes the
                // signal in and then reads the holdback, so WakeSendWindowWaiters below cannot read a stale
                // null signal while that waiter still reads the old holdback (lost wake-up).
                Interlocked.Exchange(ref _initialWindowHoldback, holdback);
            }

            if (windowRaised)
                WakeSendWindowWaiters();
        }

        /// <summary>
        /// The part of <paramref name="stream"/>'s send window a sender may use now: the window minus the
        /// INITIAL_WINDOW_SIZE increase still waiting for its ACK (#704). May be negative.
        /// </summary>
        private int SendableStreamWindow(Http2Stream stream)
        {
            // Window first, then holdback: the read loop publishes a larger holdback before it raises the
            // windows, so a raised window is never read without it.
            int window = stream.SendWindowSize;
            int holdback = Volatile.Read(ref _initialWindowHoldback);
            return holdback == 0 ? window : (int)Math.Max(int.MinValue, (long)window - holdback);
        }

        private void HandlePingFrame(Http2Frame frame)
        {
            if (frame.StreamId != 0)
                throw new Http2ProtocolException(Http2ErrorCode.ProtocolError,
                    "PING on non-zero stream");

            if (frame.Length != 8)
                throw new Http2ProtocolException(Http2ErrorCode.FrameSizeError,
                    "PING payload must be 8 bytes");

            if (frame.HasFlag(Http2FrameFlags.Ack))
            {
                OnPingAck(frame.Payload);
                return;
            }

            // RFC 9113 Section 6.7: the ACK echoes the payload. The frame's buffer belongs to the read
            // loop's lease, so the payload is copied into the queued frame. Queued, never awaited (#686).
            var ping = frame.Payload;
            long payload = 0;
            for (int i = 0; i < 8; i++)
                payload = (payload << 8) | ping[i];

            QueueControlFrame(new QueuedControlFrame(Http2FrameType.Ping, Http2FrameFlags.Ack, 0, 8, payload));
        }

        private void HandleGoAwayFrame(Http2Frame frame)
        {
            if (frame.StreamId != 0)
                throw new Http2ProtocolException(Http2ErrorCode.ProtocolError,
                    "GOAWAY on non-zero stream");

            if (frame.Length < 8)
                throw new Http2ProtocolException(Http2ErrorCode.FrameSizeError,
                    "GOAWAY payload must be at least 8 bytes");

            int lastStreamId = ((frame.Payload[0] & 0x7F) << 24) | (frame.Payload[1] << 16) |
                               (frame.Payload[2] << 8) | frame.Payload[3];
            uint errorCode = ((uint)frame.Payload[4] << 24) | ((uint)frame.Payload[5] << 16) |
                             ((uint)frame.Payload[6] << 8) | frame.Payload[7];

            // RFC 9113 Section 6.8: no new streams from now on; a later GOAWAY may lower the last stream id
            // but never raise it. Applied under _streamCreateLock, so every stream DispatchAsync registers
            // is either refused there or visible to the scan below. Queued requests are refused (not sent).
            lock (_streamCreateLock)
            {
                if (_goawayReceived)
                    lastStreamId = Math.Min(lastStreamId, _lastGoawayStreamId);

                _lastGoawayStreamId = lastStreamId;
                Volatile.Write(ref _goawayErrorCode, errorCode);
                _goawayReceived = true;
                if (errorCode == (uint)Http2ErrorCode.Http11Required)
                    MarkHttp11RequiredLocked();
                PumpAdmissionWaitersLocked();
            }

            // Streams above lastStreamId were not processed (Section 8.7): the transport replays them on
            // another connection for any method. Streams at or below it keep running (drain).
            List<(int StreamId, Http2Stream Stream, Http2RetryableRequestException Refusal)> unprocessed = null;
            foreach (var kvp in _activeStreams)
            {
                if (kvp.Key <= lastStreamId)
                    continue;

                var refusal = new Http2RetryableRequestException(
                    new UHttpError(
                        UHttpErrorType.NetworkError,
                        $"Server sent GOAWAY (error={(Http2ErrorCode)errorCode}), stream {kvp.Key} was not processed"),
                    requestNotProcessed: true,
                    http11Required: _http11Required);
                RecordPeerRefusalUnderLease(kvp.Key, kvp.Value, refusal);
                if (TryTakeActiveStream(kvp.Key, out var stream))
                {
                    unprocessed ??= new List<(int, Http2Stream, Http2RetryableRequestException)>();
                    unprocessed.Add((kvp.Key, stream, refusal));
                }
            }

            // Nothing left to drain: close now, before the unprocessed streams' requests observe their
            // failure, so a replay never finds this connection still published as alive. An upload that sees
            // the closed connection first finds the recorded refusal.
            TryCompleteDrain(inline: true);

            if (unprocessed == null)
                return;

            foreach (var (streamId, stream, refusal) in unprocessed)
                FailStreamUnderLease(streamId, stream, refusal);
        }

        private void HandleWindowUpdateFrame(Http2Frame frame)
        {
            if (frame.Length != 4)
                throw new Http2ProtocolException(Http2ErrorCode.FrameSizeError,
                    "WINDOW_UPDATE payload must be 4 bytes");

            int increment = ((frame.Payload[0] & 0x7F) << 24) | (frame.Payload[1] << 16) |
                            (frame.Payload[2] << 8) | frame.Payload[3];

            if (increment == 0)
            {
                // RFC 9113 Section 6.9: stream-level WINDOW_UPDATE with zero increment is
                // a stream error; connection-level (stream 0) is a connection error.
                if (frame.StreamId == 0)
                {
                    throw new Http2ProtocolException(Http2ErrorCode.ProtocolError,
                        "WINDOW_UPDATE increment must be non-zero");
                }

                if (TryRemoveActiveStream(frame.StreamId, out var erroredStream))
                {
                    FailStreamUnderLease(frame.StreamId, erroredStream, new Http2ProtocolException(
                        Http2ErrorCode.ProtocolError,
                        $"Invalid WINDOW_UPDATE increment=0 on stream {frame.StreamId}"));
                }

                TrackRecentlyResetStream(frame.StreamId);
                QueueRstStream(frame.StreamId, Http2ErrorCode.ProtocolError);
                return;
            }

            if (frame.StreamId == 0)
            {
                long newWindow = (long)Interlocked.CompareExchange(ref _connectionSendWindow, 0, 0) + increment;
                if (newWindow > Http2Constants.MaxWindowSize)
                    throw new Http2ProtocolException(Http2ErrorCode.FlowControlError,
                        "Connection send window overflow");
                Interlocked.Add(ref _connectionSendWindow, increment);
                WakeSendWindowWaiters();
            }
            else
            {
                if (TryAcquireActiveStream(frame.StreamId, out var stream))
                {
                    bool overflow;
                    try
                    {
                        overflow = (long)stream.SendWindowSize + increment > Http2Constants.MaxWindowSize;
                        if (overflow)
                        {
                            // RFC 9113 Section 6.9.1: a stream window above 2^31-1 is a stream error of type
                            // FLOW_CONTROL_ERROR; only the connection window overflow is a connection error.
                            if (RemoveActiveStream(frame.StreamId, stream))
                            {
                                stream.Fail(new Http2ProtocolException(Http2ErrorCode.FlowControlError,
                                    $"Stream {frame.StreamId} send window overflow"));
                            }
                        }
                        else
                        {
                            stream.AdjustSendWindowSize(increment);
                        }
                    }
                    finally
                    {
                        stream.ReleaseLease();
                    }

                    if (overflow)
                    {
                        TrackRecentlyResetStream(frame.StreamId);
                        QueueRstStream(frame.StreamId, Http2ErrorCode.FlowControlError);
                        return;
                    }

                    WakeSendWindowWaiters();
                }
            }
        }

        private void HandlePriorityFrame(Http2Frame frame)
        {
            // RFC 9113 Section 6.3: PRIORITY on stream 0 is a connection error of type PROTOCOL_ERROR.
            if (frame.StreamId == 0)
                throw new Http2ProtocolException(Http2ErrorCode.ProtocolError,
                    "PRIORITY frame on stream 0");

            // The priority scheme is deprecated (Section 5.3.2) and the frame never changes stream state, so
            // its fields (dependency, weight) are ignored: a self-dependency is not an error.
            if (frame.Length == 5)
                return;

            // A length other than 5 is a stream error of type FRAME_SIZE_ERROR (Section 6.3): only that
            // stream ends, every other stream continues (Section 5.4.2). The frame is valid in any stream
            // state, but RST_STREAM is not: never on an idle stream (Section 6.4), and not again on a
            // stream that is already closed (Sections 5.1, 5.4.2), so a frame for a stream that is not
            // active is dropped.
            if (!TryRemoveActiveStream(frame.StreamId, out var erroredStream))
                return;

            FailStreamUnderLease(frame.StreamId, erroredStream, new Http2ProtocolException(
                Http2ErrorCode.FrameSizeError,
                $"PRIORITY frame payload must be 5 bytes on stream {frame.StreamId}"));
            TrackRecentlyResetStream(frame.StreamId);
            QueueRstStream(frame.StreamId, Http2ErrorCode.FrameSizeError);
        }

        private void HandleRstStreamFrame(Http2Frame frame)
        {
            if (frame.StreamId == 0)
                throw new Http2ProtocolException(Http2ErrorCode.ProtocolError,
                    "RST_STREAM on stream 0");

            if (frame.Length != 4)
                throw new Http2ProtocolException(Http2ErrorCode.FrameSizeError,
                    "RST_STREAM payload must be 4 bytes");

            uint errorCode = ((uint)frame.Payload[0] << 24) | ((uint)frame.Payload[1] << 16) |
                             ((uint)frame.Payload[2] << 8) | frame.Payload[3];

            if (!_activeStreams.TryGetValue(frame.StreamId, out var stream))
                return;

            // After a complete response, RST_STREAM(NO_ERROR) only stops the upload: the response
            // is kept (RFC 9113 Section 8.1); Fail leaves a completed body untouched.
            var error = new UHttpError(
                UHttpErrorType.NetworkError,
                $"RST_STREAM: {(Http2ErrorCode)errorCode}");

            // REFUSED_STREAM: the peer did no application processing (RFC 9113 Section 8.7), so the
            // transport may replay the request for any method. A stream error never ends the
            // connection (Section 5.4.2). HTTP_1_1_REQUIRED (Section 7) is no guarantee that the
            // request was not processed, and the connection takes no more requests (#707).
            bool http11Required = errorCode == (uint)Http2ErrorCode.Http11Required;
            bool refused = errorCode == (uint)Http2ErrorCode.RefusedStream;
            Http2RetryableRequestException refusal = null;
            if (refused || http11Required)
            {
                refusal = new Http2RetryableRequestException(error, requestNotProcessed: refused, http11Required);
                RecordPeerRefusalUnderLease(frame.StreamId, stream, refusal);
            }

            // Another path (a cancellation, a finished upload) may have ended the stream meanwhile.
            bool removed = http11Required
                ? TryRemoveHttp11RequiredStream(frame.StreamId, out stream)
                : TryRemoveActiveStream(frame.StreamId, out stream);
            if (!removed)
                return;

            FailStreamUnderLease(frame.StreamId, stream, refusal ?? new UHttpException(error));

            // TryRemoveHttp11RequiredStream leaves the close of an idle connection to this point.
            if (http11Required)
                TryCompleteDrain(inline: true);
        }

        private void RejectPushPromise(Http2Frame frame)
        {
            // RFC 9113 Section 8.4:
            // A client that sent SETTINGS_ENABLE_PUSH = 0 MUST treat PUSH_PROMISE as
            // a connection error of type PROTOCOL_ERROR.
            if (!_localSettings.EnablePush)
                throw new Http2ProtocolException(Http2ErrorCode.ProtocolError,
                    "Received PUSH_PROMISE after advertising ENABLE_PUSH=0");

            if (frame.StreamId == 0)
                throw new Http2ProtocolException(Http2ErrorCode.ProtocolError,
                    "PUSH_PROMISE frame on stream 0");

            int payloadStart = 0;
            int payloadLength = frame.Length;
            if (frame.HasFlag(Http2FrameFlags.Padded))
            {
                if (frame.Length < 1)
                    throw new Http2ProtocolException(Http2ErrorCode.ProtocolError,
                        "PUSH_PROMISE frame too short for padding");
                payloadStart = 1;
                payloadLength -= 1 + frame.Payload[0];
            }

            if (payloadLength < 4)
                throw new Http2ProtocolException(Http2ErrorCode.ProtocolError,
                    "PUSH_PROMISE frame too short for promised stream id");

            int promisedStreamId = ((frame.Payload[payloadStart] & 0x7F) << 24) |
                                   (frame.Payload[payloadStart + 1] << 16) |
                                   (frame.Payload[payloadStart + 2] << 8) |
                                   frame.Payload[payloadStart + 3];

            // RFC 9113 Sections 5.1.1 and 6.6: the promised id must be a new server id (even and above every
            // id already reserved); anything else is a connection error of type PROTOCOL_ERROR.
            if (promisedStreamId == 0 || (promisedStreamId & 1) != 0 || promisedStreamId <= _highestPromisedStreamId)
                throw new Http2ProtocolException(Http2ErrorCode.ProtocolError,
                    $"PUSH_PROMISE promises illegal stream id {promisedStreamId}");

            _highestPromisedStreamId = promisedStreamId;

            // RFC 9113 Section 4.3: the promised request's field block must be decoded (and its
            // CONTINUATION frames accepted) even though the push is refused, or the HPACK table desyncs.
            BeginHeaderBlock(frame, payloadStart + 4, payloadLength - 4, endStream: false, isPushPromise: true);

            // RFC 9113 Sections 5.1 and 8.4: the refused stream is closed. Tracking it as reset makes late
            // DATA on it a silent discard (its connection credit is still returned) instead of one more
            // RST_STREAM per frame (#678).
            TrackRecentlyResetStream(promisedStreamId);
            QueueRstStream(promisedStreamId, Http2ErrorCode.RefusedStream);
        }
    }
}
