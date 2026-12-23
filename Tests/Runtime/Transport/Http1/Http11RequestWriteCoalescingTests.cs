using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// #634: one stream write per chunk, and the first body read leaves with the head when it is ready without
    /// waiting. The bytes on the wire stay the same; a source that is not ready never holds the head back.
    /// </summary>
    [TestFixture]
    public sealed class Http11RequestWriteCoalescingTests
    {
        // Guard only; it never synchronizes a test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(15);

        private const string ChunkedHead =
            "POST /upload HTTP/1.1\r\nHost: example.test\r\nTransfer-Encoding: chunked\r\n" +
            "User-Agent: TurboHTTP/1.0\r\nConnection: keep-alive\r\n\r\n";

        [Test]
        public void SerializeBody_HundredByteChunk_IsOneWrite()
        {
            AssertAsync.Run(async () =>
            {
                var data = new string('a', 100);
                using var request = Post(new ScriptedBody(data));
                using var stream = new RecordingStream();
                using var session = await request.Content.OpenReadSessionAsync(CancellationToken.None);

                await Http11RequestSerializer.SerializeBodyAsync(
                    stream, request.Content, session, CancellationToken.None);

                CollectionAssert.AreEqual(new[] { "64\r\n" + data + "\r\n", "0\r\n\r\n" }, stream.Writes);
            }, Guard);
        }

        [Test]
        public void SerializeBody_FullSendBufferChunk_IsOneWriteOfTheConfiguredSize()
        {
            AssertAsync.Run(async () =>
            {
                var data = new string('b', 0xABC + 1);
                using var request = Post(new ScriptedBody(data));
                using var stream = new RecordingStream();
                using var session = await request.Content.OpenReadSessionAsync(CancellationToken.None);

                await Http11RequestSerializer.SerializeBodyAsync(
                    stream, request.Content, session, CancellationToken.None, writeState: null,
                    streamingOptions: new StreamingOptions { DefaultStreamingSendBufferBytes = 0xABC });

                CollectionAssert.AreEqual(
                    new[] { "ABC\r\n" + new string('b', 0xABC) + "\r\n", "1\r\nb\r\n", "0\r\n\r\n" }, stream.Writes);
            }, Guard);
        }

        [Test]
        public void Serialize_ReadyChunkedBody_FirstChunkLeavesWithTheHead()
        {
            AssertAsync.Run(async () =>
            {
                using var request = Post(new ScriptedBody("hello", "world!"))
                    .WithRequestTrailers(new[] { "X-Sum" }, () =>
                    {
                        var trailers = new HttpHeaders();
                        trailers.Set("X-Sum", "1");
                        return trailers;
                    });
                using var stream = new RecordingStream();
                var writeState = new Http11RequestWriteState();

                await Http11RequestSerializer.SerializeAsync(request, stream, CancellationToken.None, writeState);

                CollectionAssert.AreEqual(
                    new[]
                    {
                        ChunkedHead.Replace("chunked\r\n", "chunked\r\nTrailer: X-Sum\r\n") + "5\r\nhello\r\n",
                        "6\r\nworld!\r\n",
                        "0\r\nX-Sum: 1\r\n\r\n",
                    },
                    stream.Writes);
                Assert.AreEqual(11, writeState.BodyBytesWritten);
                Assert.IsTrue(writeState.HasWrittenCompleteMessage);
            }, Guard);
        }

        [Test]
        public void Serialize_ReadyKnownLengthBody_IsOneWrite_AndNothingPastContentLength()
        {
            AssertAsync.Run(async () =>
            {
                // The source holds more than the declared length: only the declared bytes may leave.
                using var request = Post(new ScriptedBody("hello-and-more"), contentLength: 5);
                using var stream = new RecordingStream();
                var writeState = new Http11RequestWriteState();

                await Http11RequestSerializer.SerializeAsync(request, stream, CancellationToken.None, writeState);

                Assert.AreEqual(1, stream.Writes.Count);
                StringAssert.Contains("\r\nContent-Length: 5\r\n", stream.Writes[0]);
                StringAssert.EndsWith("\r\n\r\nhello", stream.Writes[0]);
                Assert.AreEqual(5, writeState.BodyBytesWritten);
            }, Guard);
        }

        [Test]
        public void Serialize_KnownLengthBodyInSeveralReads_ContinuesAfterTheFirst()
        {
            AssertAsync.Run(async () =>
            {
                using var request = Post(new ScriptedBody("abc", "defgh"), contentLength: 7);
                using var stream = new RecordingStream();

                await Http11RequestSerializer.SerializeAsync(request, stream, CancellationToken.None);

                Assert.AreEqual(2, stream.Writes.Count);
                StringAssert.EndsWith("\r\n\r\nabc", stream.Writes[0]);
                Assert.AreEqual("defg", stream.Writes[1]);
            }, Guard);
        }

        [Test]
        public void Serialize_FirstReadAboveTheThreshold_HeadLeavesAlone()
        {
            AssertAsync.Run(async () =>
            {
                using var request = Post(new ScriptedBody("hello"));
                using var stream = new RecordingStream();

                await Http11RequestSerializer.SerializeAsync(
                    request, stream, CancellationToken.None, writeState: null,
                    streamingOptions: new StreamingOptions { SmallBufferedRequestThresholdBytes = 4 });

                CollectionAssert.AreEqual(new[] { ChunkedHead, "5\r\nhello\r\n", "0\r\n\r\n" }, stream.Writes);
            }, Guard);
        }

        [Test]
        public void Serialize_SourceNotReady_HeadLeavesFirst_AndTheReadIsNotRepeated([Values(false, true)] bool slowOpen)
        {
            AssertAsync.Run(async () =>
            {
                var gate = NewSignal();
                var body = new ScriptedBody("hello") { FirstReadGate = slowOpen ? null : gate.Task };
                using var request = Post(body, openGate: slowOpen ? gate.Task : null);
                using var stream = new RecordingStream();

                var send = Http11RequestSerializer.SerializeAsync(request, stream, CancellationToken.None);

                // The recording stream completes synchronously, so the head is out when the call returns.
                CollectionAssert.AreEqual(new[] { ChunkedHead }, stream.Writes);
                Assert.IsFalse(send.IsCompleted);

                gate.SetResult(true);
                await send;

                CollectionAssert.AreEqual(new[] { ChunkedHead, "5\r\nhello\r\n", "0\r\n\r\n" }, stream.Writes);
                Assert.IsTrue(body.IsDisposed);
            }, Guard);
        }

        [Test]
        public void Serialize_FailingFirstRead_HeadIsStillSent_AndTheFaultIsTheRequests()
        {
            AssertAsync.Run(async () =>
            {
                var boom = new IOException("body source failed");
                var body = new ScriptedBody("hello") { FirstReadGate = Task.FromException(boom) };
                using var request = Post(body);
                using var stream = new RecordingStream();
                var writeState = new Http11RequestWriteState();

                var failure = await CaptureAsync(
                    Http11RequestSerializer.SerializeAsync(request, stream, CancellationToken.None, writeState));

                Assert.IsInstanceOf<Http11RequestException>(failure);
                Assert.AreSame(boom, failure.InnerException);
                Assert.IsTrue(writeState.BodySourceFailed);
                CollectionAssert.AreEqual(new[] { ChunkedHead }, stream.Writes);
                Assert.IsTrue(body.IsDisposed);
            }, Guard);
        }

        [Test]
        public void Serialize_ReadCountPastTheRequest_FailsAndSendsNoBodyByte()
        {
            AssertAsync.Run(async () =>
            {
                using var request = Post(new ScriptedBody("hello") { ReportedExtraBytes = 3 }, contentLength: 5);
                using var stream = new RecordingStream();
                var writeState = new Http11RequestWriteState();

                var failure = await CaptureAsync(
                    Http11RequestSerializer.SerializeAsync(request, stream, CancellationToken.None, writeState));

                Assert.IsInstanceOf<Http11RequestException>(failure);
                Assert.IsTrue(writeState.BodySourceFailed);
                Assert.AreEqual(0, writeState.BodyBytesWritten);
                Assert.AreEqual(1, stream.Writes.Count);
                StringAssert.EndsWith("\r\n\r\n", stream.Writes[0]);
            }, Guard);
        }

        [Test]
        public void SerializeHeaders_StreamedBody_SendsTheHeadAloneAndLeavesTheSourceClosed()
        {
            AssertAsync.Run(async () =>
            {
                int opens = 0;
                using var request = new UHttpRequest(HttpMethod.POST, new Uri("http://example.test/upload"))
                    .WithBodyFactory(_ =>
                    {
                        opens++;
                        return new ValueTask<Stream>(new ScriptedBody("hello"));
                    });
                using var stream = new RecordingStream();

                // The Expect: 100-continue path: the body waits for the server's answer.
                await Http11RequestSerializer.SerializeHeadersAsync(request, stream, CancellationToken.None);

                CollectionAssert.AreEqual(new[] { ChunkedHead }, stream.Writes);
                Assert.AreEqual(0, opens);
            }, Guard);
        }

        [Test]
        public void Serialize_WriteOfHeadAndFirstReadFails_BodyIsNotCommittedAndCanBeSentAgain()
        {
            AssertAsync.Run(async () =>
            {
                using var request = Post(() => new ScriptedBody("hello"));
                var writeState = new Http11RequestWriteState();
                using var broken = new RecordingStream { WriteFault = new IOException("reset") };

                var failure = await CaptureAsync(
                    Http11RequestSerializer.SerializeAsync(request, broken, CancellationToken.None, writeState));

                Assert.AreSame(broken.WriteFault, failure);
                Assert.IsFalse(writeState.HasCommittedBodyBytes);
                Assert.IsFalse(writeState.BodySourceFailed);

                using var stream = new RecordingStream();
                await Http11RequestSerializer.SerializeAsync(request, stream, CancellationToken.None);
                CollectionAssert.AreEqual(new[] { ChunkedHead + "5\r\nhello\r\n", "0\r\n\r\n" }, stream.Writes);
            }, Guard);
        }

        [Test]
        public void Serialize_HeadWriteFailsWhileTheSourceWorks_SourceIsCancelledAndTheBodyCanBeSentAgain(
            [Values(false, true)] bool slowOpen)
        {
            AssertAsync.Run(async () =>
            {
                var never = NewSignal().Task;
                var slow = new ScriptedBody("unused") { FirstReadGate = slowOpen ? null : never };
                int opens = 0;
                using var request = new UHttpRequest(HttpMethod.POST, new Uri("http://example.test/upload"))
                    .WithBodyFactory(async token =>
                    {
                        if (opens++ > 0)
                            return new ScriptedBody("hello");
                        if (slowOpen)
                            await UntilCancelledAsync(token);
                        return slow;
                    });
                using var broken = new RecordingStream { WriteFault = new IOException("reset") };

                // The token never fires here: only the serializer's own cancel can end the source.
                var failure = await CaptureAsync(
                    Http11RequestSerializer.SerializeAsync(request, broken, CancellationToken.None));

                Assert.AreSame(broken.WriteFault, failure);
                if (!slowOpen)
                    Assert.IsTrue(slow.IsDisposed);
                Assert.IsFalse(slow.DisposedDuringRead);

                using var stream = new RecordingStream();
                await Http11RequestSerializer.SerializeAsync(request, stream, CancellationToken.None);
                CollectionAssert.AreEqual(new[] { ChunkedHead + "5\r\nhello\r\n", "0\r\n\r\n" }, stream.Writes);
            }, Guard);
        }

        [Test]
        public void Serialize_CancelledWhileTheSourceIgnoresItsToken_EndsAtOnceAndReleasesTheSourceLater()
        {
            AssertAsync.Run(async () =>
            {
                var gate = NewSignal();
                var body = new ScriptedBody("hello") { FirstReadGate = gate.Task, IgnoresToken = true };
                using var request = Post(body);
                using var stream = new RecordingStream { WriteGate = NewSignal().Task };
                using var cts = new CancellationTokenSource();

                var send = Http11RequestSerializer.SerializeAsync(request, stream, cts.Token);
                cts.Cancel();

                Assert.IsInstanceOf<OperationCanceledException>(await CaptureAsync(send));
                Assert.IsFalse(body.IsDisposed, "the read still uses the source");

                gate.SetResult(true);
                await body.Disposed;
                Assert.IsFalse(body.DisposedDuringRead);
            }, Guard);
        }

        [Test]
        public void Serialize_EarlyFinalResponseWhileTheFirstReadWaits_StopsAndReleasesTheSource()
        {
            AssertAsync.Run(async () =>
            {
                using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                listener.Listen(1);
                using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                await client.ConnectAsync(listener.LocalEndPoint);
                using var server = await listener.AcceptAsync();
                var response = Encoding.ASCII.GetBytes("HTTP/1.1 413 Content Too Large\r\n\r\n");
                server.Send(response);
                while (client.Available < response.Length)
                    Assert.IsTrue(client.Poll(-1, SelectMode.SelectRead));

                var body = new ScriptedBody("hello") { FirstReadGate = NewSignal().Task };
                using var request = Post(body);
                using var stream = new RecordingStream();
                var writeState = new Http11RequestWriteState();

                await Http11RequestSerializer.SerializeAsync(
                    request, stream, CancellationToken.None, writeState, earlyResponseSocket: client);

                Assert.IsTrue(writeState.StoppedForEarlyResponse);
                Assert.IsFalse(writeState.HasWrittenCompleteMessage);
                Assert.IsFalse(writeState.BodySourceFailed);
                CollectionAssert.AreEqual(new[] { ChunkedHead }, stream.Writes);
                Assert.IsTrue(body.IsDisposed);
                Assert.IsFalse(body.DisposedDuringRead);
            }, Guard);
        }

        private static UHttpRequest Post(ScriptedBody body, long? contentLength = null, Task openGate = null) =>
            new UHttpRequest(HttpMethod.POST, new Uri("http://example.test/upload"))
                .WithBodyFactory(_ => OpenAsync(body, openGate), contentLength);

        private static UHttpRequest Post(Func<Stream> open) =>
            new UHttpRequest(HttpMethod.POST, new Uri("http://example.test/upload"))
                .WithBodyFactory(_ => new ValueTask<Stream>(open()));

        private static async ValueTask<Stream> OpenAsync(Stream body, Task gate)
        {
            if (gate != null)
                await gate;
            return body;
        }

        private static TaskCompletionSource<bool> NewSignal() =>
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        private static async Task UntilCancelledAsync(CancellationToken token)
        {
            var cancelled = NewSignal();
            using (token.Register(() => cancelled.TrySetCanceled()))
                await cancelled.Task;
        }

        private static async Task<Exception> CaptureAsync(Task task)
        {
            try
            {
                await task;
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        /// <summary>Records each write as text; writes complete synchronously unless gated or failing.</summary>
        private sealed class RecordingStream : Stream
        {
            internal List<string> Writes { get; } = new List<string>();
            internal Exception WriteFault { get; set; }
            internal Task WriteGate { get; set; }

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (WriteFault != null)
                    return new ValueTask(Task.FromException(WriteFault));

                Writes.Add(Encoding.ASCII.GetString(buffer.ToArray()));
                return WriteGate == null ? default : new ValueTask(WriteGate);
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                WriteAsync(new ReadOnlyMemory<byte>(buffer, offset, count), cancellationToken).AsTask();

            public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        /// <summary>
        /// A body source that hands out its parts one read at a time, synchronously unless
        /// <see cref="FirstReadGate"/> holds the first read.
        /// </summary>
        private sealed class ScriptedBody : Stream
        {
            private readonly Queue<byte[]> _parts = new Queue<byte[]>();
            private readonly TaskCompletionSource<bool> _disposed = NewSignal();
            private byte[] _rest = Array.Empty<byte>();
            private Task _gate;
            private int _reading;
            private int _disposedDuringRead;

            internal ScriptedBody(params string[] parts)
            {
                foreach (var part in parts)
                    _parts.Enqueue(Encoding.ASCII.GetBytes(part));
            }

            internal Task FirstReadGate { set => _gate = value; }
            internal bool IgnoresToken { get; set; }
            internal int ReportedExtraBytes { get; set; }
            internal Task Disposed => _disposed.Task;
            internal bool IsDisposed => _disposed.Task.IsCompleted;
            internal bool DisposedDuringRead => Volatile.Read(ref _disposedDuringRead) != 0;

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                var gate = _gate;
                _gate = null;
                return gate == null
                    ? new ValueTask<int>(Take(buffer))
                    : new ValueTask<int>(ReadGatedAsync(gate, buffer, cancellationToken));
            }

            private async Task<int> ReadGatedAsync(Task gate, Memory<byte> buffer, CancellationToken token)
            {
                Interlocked.Exchange(ref _reading, 1);
                try
                {
                    if (IgnoresToken)
                    {
                        await gate;
                    }
                    else
                    {
                        await await Task.WhenAny(gate, UntilCancelledAsync(token));
                    }

                    return Take(buffer);
                }
                finally
                {
                    Interlocked.Exchange(ref _reading, 0);
                }
            }

            private int Take(Memory<byte> buffer)
            {
                if (_rest.Length == 0 && _parts.Count > 0)
                    _rest = _parts.Dequeue();
                int count = Math.Min(buffer.Length, _rest.Length);
                _rest.AsSpan(0, count).CopyTo(buffer.Span);
                _rest = _rest.AsSpan(count).ToArray();
                return count + ReportedExtraBytes;
            }

            protected override void Dispose(bool disposing)
            {
                if (Volatile.Read(ref _reading) != 0)
                    Interlocked.Exchange(ref _disposedDuringRead, 1);
                _disposed.TrySetResult(true);
                base.Dispose(disposing);
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
