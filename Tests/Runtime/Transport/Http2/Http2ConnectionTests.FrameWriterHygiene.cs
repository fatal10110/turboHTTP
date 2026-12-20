using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    public partial class Http2ConnectionTests
    {
        // --- #695: one control-frame writer, one failure policy, one reject-DATA-and-reset helper ---

        [Test]
        public void FrameWriter_InitialSettingsWriteFailure_FailsAndClosesTheConnection()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var stream = new FailAfterPrefaceStream();
                var conn = new Http2Connection(stream, new Http2Options(), new StreamingOptions());
                try
                {
                    Exception failure = null;
                    try
                    {
                        await conn.InitializeAsync(cts.Token);
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }

                    Assert.IsInstanceOf<IOException>(failure, "the write error reaches the caller unchanged");
                    Assert.IsFalse(conn.IsAlive);

                    // A failed frame write fails the connection, which closes its transport stream
                    // (ScheduleDisposeAfterFailure), for the initial SETTINGS as for every other frame.
                    await WithWatchdog(stream.Disposed, cts.Token);
                }
                finally
                {
                    conn.Dispose();
                }
            });
        }

        [Test]
        public void FrameWriter_DisposeGoAway_IsNoErrorWithLastStreamZero()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                // The setup has read the client's SETTINGS ACK, but its writer may still hold _writeLock.
                // Wait until the lock is free (and give it back), so Dispose's Wait(0) takes it and the
                // GOAWAY is written. The stream close after it keeps the written bytes readable
                // (TestDuplexStream.CompleteWriting appends the end marker after the queued chunks).
                var writeLock = GetWriteLock(conn);
                await writeLock.WaitAsync(cts.Token);
                writeLock.Release();

                conn.Dispose();

                var goAway = await serverCodec.ReadFrameAsync(16384, cts.Token);

                Assert.AreEqual(Http2FrameType.GoAway, goAway.Type);
                Assert.AreEqual(0, goAway.StreamId);
                Assert.AreEqual(8, goAway.Length);
                for (int i = 0; i < 8; i++)
                    Assert.AreEqual(0, goAway.Payload[i], "last stream 0, NO_ERROR: byte " + i);
            });
        }

        [Test]
        public void FrameWriter_ConnectionErrorGoAway_CarriesTheErrorCode()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                // RFC 9113 Section 6.1: DATA on stream 0 is a connection error of type PROTOCOL_ERROR.
                await serverCodec.WriteFrameAsync(new Http2Frame
                {
                    Type = Http2FrameType.Data,
                    Flags = Http2FrameFlags.None,
                    StreamId = 0,
                    Payload = new byte[] { 1 },
                    Length = 1
                }, cts.Token);

                Http2Frame goAway;
                do
                {
                    goAway = await serverCodec.ReadFrameAsync(16384, cts.Token);
                }
                while (goAway.Type != Http2FrameType.GoAway);

                Assert.AreEqual(0, goAway.StreamId);
                Assert.AreEqual(8, goAway.Length);
                Assert.AreEqual(0, goAway.Payload[0] | goAway.Payload[1] | goAway.Payload[2] | goAway.Payload[3],
                    "last stream id 0: push is disabled");
                uint errorCode = ((uint)goAway.Payload[4] << 24) | ((uint)goAway.Payload[5] << 16)
                    | ((uint)goAway.Payload[6] << 8) | goAway.Payload[7];
                Assert.AreEqual((uint)Http2ErrorCode.ProtocolError, errorCode);
                conn.Dispose();
            });
        }

        [Test]
        public void RejectData_AfterPeerResetStream_IsAnsweredWithRstStreamClosed()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);
                var requestDecoder = new HpackDecoder();

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/reset"));
                var task = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                var headers = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);
                requestDecoder.Decode(headers.Payload, 0, headers.Length);
                int streamId = headers.StreamId;

                await serverCodec.WriteFrameAsync(new Http2Frame
                {
                    Type = Http2FrameType.RstStream,
                    Flags = Http2FrameFlags.None,
                    StreamId = streamId,
                    Payload = new byte[] { 0, 0, 0, (byte)Http2ErrorCode.InternalError },
                    Length = 4
                }, cts.Token);
                await TestHelpers.AssertThrowsInstanceOfAsync<UHttpException>(async () => await task);

                // RFC 9113 Section 5.1: after receiving RST_STREAM, any frame but PRIORITY on the stream is a
                // stream error of type STREAM_CLOSED. The client never reset this stream itself.
                await serverCodec.WriteFrameAsync(BuildDataFrame(streamId, "late", endStream: false), cts.Token);
                await AssertResetAsync(serverCodec, streamId, Http2ErrorCode.StreamClosed, cts.Token);

                await AssertNextRequestSucceedsAsync(conn, serverCodec, requestDecoder, streamId, cts.Token);
                conn.Dispose();
            });
        }

        /// <summary>Accepts the 24-byte connection preface and fails every later write.</summary>
        private sealed class FailAfterPrefaceStream : Stream
        {
            private const int PrefaceLength = 24;
            private readonly TaskCompletionSource<bool> _disposed =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _written;

            public Task Disposed => _disposed.Task;

            public override bool CanRead => true;
            public override bool CanWrite => true;
            public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count) => 0;

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                Task.FromResult(0);

            public override void Write(byte[] buffer, int offset, int count) => Accept(count);

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                Accept(count);
                return Task.CompletedTask;
            }

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                Accept(buffer.Length);
                return default;
            }

            public override void Flush()
            {
            }

            public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                _disposed.TrySetResult(true);
                base.Dispose(disposing);
            }

            private void Accept(int count)
            {
                if (_written >= PrefaceLength)
                    throw new IOException("simulated write failure after the connection preface");
                _written += count;
            }
        }
    }
}
