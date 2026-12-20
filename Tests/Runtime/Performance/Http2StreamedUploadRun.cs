using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Performance
{
    /// <summary>
    /// One HTTP/2 streamed upload (#1263): <see cref="Http2Connection.SendStreamingDataAsync"/> sends a
    /// <c>WithStreamBody</c> request into a sink that parses the frames. The connection is never initialized
    /// (no read loop, no peer), its connection send window and the stream window are opened up front, the body
    /// source and the sink complete synchronously and nothing else holds the write lock, so every DATA write
    /// completes synchronously and the whole upload runs on the calling thread. The request, its read session,
    /// the connection and the stream are created outside the measured section. Engine-free: the Unity gate
    /// (<c>StreamingAllocationGateTests.Http2Upload.cs</c>) and the .NET harness
    /// (<see cref="Http2StreamedUploadAllocationTests"/>) share it.
    /// </summary>
    internal sealed class Http2StreamedUploadRun : IDisposable
    {
        internal const int SendBufferBytes = 4096;
        internal const int ChunkCount = 512;
        private const int StreamId = 1;

        private static readonly byte[] s_payload = CreatePayload(SendBufferBytes * ChunkCount);

        private static readonly FieldInfo s_connectionSendWindow = typeof(Http2Connection).GetField(
            "_connectionSendWindow", BindingFlags.NonPublic | BindingFlags.Instance);

        private readonly bool _knownLength;
        private readonly Http2FrameCountingSink _sink = new Http2FrameCountingSink();
        private readonly Http2Connection _connection;
        private readonly UHttpRequest _request;
        private readonly Http2Stream _stream;
        private readonly RequestBodyReadSession _session;
        private long _bytesSent = -1;

        internal Http2StreamedUploadRun(bool knownLength)
        {
            _knownLength = knownLength;
            _connection = new Http2Connection(
                _sink,
                "phase22a.local",
                443,
                new Http2Options(),
                new StreamingOptions { DefaultStreamingSendBufferBytes = SendBufferBytes });

            if (s_connectionSendWindow == null)
                throw new InvalidOperationException("Http2Connection._connectionSendWindow was not found.");
            s_connectionSendWindow.SetValue(_connection, int.MaxValue);

            _request = new UHttpRequest(HttpMethod.POST, new Uri("https://phase22a.local/http2-upload"));
            _request.WithStreamBody(
                new DeterministicBodyStream(s_payload),
                knownLength ? s_payload.Length : (long?)null);

            _stream = new Http2Stream();
            _stream.Initialize(
                StreamId,
                _request,
                NoOpHttpHandler.Instance,
                new RequestContext(_request),
                int.MaxValue,
                65535,
                _connection);

            ValueTask<RequestBodyReadSession> open = _request.Content.OpenReadSessionAsync(CancellationToken.None);
            if (!open.IsCompletedSuccessfully)
                throw new InvalidOperationException("The request body read session did not open synchronously.");

            _session = open.Result;
        }

        /// <summary>Non-empty DATA frames written (the unit the gates divide by).</summary>
        internal int DataFrames => _sink.DataFrames;

        /// <summary>Sends the whole body; throws when the upload did not complete on the calling thread.</summary>
        internal void Send()
        {
            Task<long> send = _connection.SendStreamingDataAsync(StreamId, _session, null, _stream, CancellationToken.None);
            if (!send.IsCompleted)
                throw new InvalidOperationException("The HTTP/2 upload did not complete synchronously.");

            _bytesSent = send.GetAwaiter().GetResult();
        }

        internal void AssertFraming()
        {
            Assert.AreEqual(s_payload.Length, _bytesSent, "bytes reported sent");
            Assert.AreEqual(s_payload.Length, _sink.DataPayloadBytes, "DATA payload bytes on the wire");
            Assert.AreEqual(0, _sink.OtherFrames, "only DATA frames are written");
            Assert.IsTrue(_sink.EndStreamSeen, "the last DATA frame carries END_STREAM");
            Assert.GreaterOrEqual(_sink.DataFrames, ChunkCount, "the body was not streamed in send-buffer chunks");
            Assert.AreEqual(
                _knownLength ? 0 : 1,
                _sink.EmptyDataFrames,
                "an unknown-length body ends with one empty END_STREAM frame, a known-length one on its last chunk");
        }

        public void Dispose()
        {
            _session.Dispose();
            _request.Dispose();
            _connection.Dispose();
        }

        private static byte[] CreatePayload(int length)
        {
            var payload = new byte[length];
            for (var i = 0; i < payload.Length; i++)
                payload[i] = (byte)('a' + (i % 26));
            return payload;
        }

        /// <summary>
        /// A write-only sink that parses the HTTP/2 frames written to it without allocating: frame header
        /// bytes go into a fixed buffer, payload bytes are counted and dropped.
        /// </summary>
        private sealed class Http2FrameCountingSink : Stream
        {
            private const int FrameHeaderSize = 9;
            private readonly byte[] _header = new byte[FrameHeaderSize];
            private int _headerFilled;
            private int _payloadRemaining;
            private bool _currentIsData;

            internal int DataFrames { get; private set; }
            internal int EmptyDataFrames { get; private set; }
            internal int OtherFrames { get; private set; }
            internal long DataPayloadBytes { get; private set; }
            internal bool EndStreamSeen { get; private set; }

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count) =>
                Record(new ReadOnlySpan<byte>(buffer, offset, count));

            public override void Write(ReadOnlySpan<byte> buffer) => Record(buffer);

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                Record(new ReadOnlySpan<byte>(buffer, offset, count));
                return Task.CompletedTask;
            }

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                Record(buffer.Span);
                return default;
            }

            public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            private void Record(ReadOnlySpan<byte> bytes)
            {
                while (!bytes.IsEmpty)
                {
                    if (_payloadRemaining > 0)
                    {
                        int take = Math.Min(_payloadRemaining, bytes.Length);
                        if (_currentIsData)
                            DataPayloadBytes += take;
                        _payloadRemaining -= take;
                        bytes = bytes.Slice(take);
                        continue;
                    }

                    _header[_headerFilled++] = bytes[0];
                    bytes = bytes.Slice(1);
                    if (_headerFilled < FrameHeaderSize)
                        continue;

                    _headerFilled = 0;
                    int length = (_header[0] << 16) | (_header[1] << 8) | _header[2];
                    _currentIsData = _header[3] == (byte)Http2FrameType.Data;
                    if (_currentIsData)
                    {
                        if (length == 0)
                            EmptyDataFrames++;
                        else
                            DataFrames++;
                        if ((_header[4] & (byte)Http2FrameFlags.EndStream) != 0)
                            EndStreamSeen = true;
                    }
                    else
                    {
                        OtherFrames++;
                    }

                    _payloadRemaining = length;
                }
            }
        }
    }
}
