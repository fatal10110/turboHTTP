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
using TurboHTTP.Transport;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// Drives <see cref="Http11Exchange"/> over an in-memory duplex stream (#675): no pool, no socket,
    /// no loopback server. The scripted stream releases response bytes only at the step the scenario
    /// names (after the request head, after the body), so every interleaving is reached by
    /// construction, not by timing.
    /// </summary>
    [TestFixture]
    public class Http11ExchangeTests
    {
        private const string Body = "hello-body";
        private const string Continue = "HTTP/1.1 100 Continue\r\n\r\n";
        private const string EarlyHints = "HTTP/1.1 103 Early Hints\r\nLink: </a.css>\r\n\r\n";
        private const string Ok = "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok";
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

        [Test]
        public void OneShot_WithoutExpect_SendsWholeRequestAndReturnsFinalHead()
        {
            AssertAsync.Run(async () =>
            {
                var stream = new ScriptedDuplexStream();
                stream.Enqueue(Ok);
                var request = Post();
                var writeState = new Http11RequestWriteState();

                using var head = await SendAsync(stream, request, writeState);

                Assert.AreEqual((int)HttpStatusCode.OK, head.StatusCode);
                Assert.IsTrue(head.KeepAlive);
                string written = stream.WrittenText;
                StringAssert.StartsWith("POST /upload HTTP/1.1\r\n", written);
                StringAssert.DoesNotContain("Expect:", written);
                StringAssert.EndsWith("\r\n\r\n" + Body, written);
                Assert.IsTrue(writeState.HasWrittenCompleteMessage);
                Assert.AreEqual(0, stream.AbortCallbacks, "a successful exchange never aborts the connection");
                Assert.AreEqual(0, stream.DisposeCount);

                // The head hands its reader to the body: the bytes after the head are the body.
                await using var body = new Http11ResponseBodySource(
                    head, settleConnection: null, settleState: null, CancellationToken.None, Guard);
                Assert.AreEqual("ok", await ReadAllAsync(body));
            }, Guard);
        }

        [Test]
        public void OneShot_InterimResponses_AreSkipped()
        {
            AssertAsync.Run(async () =>
            {
                var stream = new ScriptedDuplexStream();
                stream.Enqueue(EarlyHints + EarlyHints + Ok);

                using var head = await SendAsync(stream, Post(), new Http11RequestWriteState());

                Assert.AreEqual((int)HttpStatusCode.OK, head.StatusCode);
            }, Guard);
        }

        [Test]
        public void OneShot_TooManyInterimResponses_FailsAsMalformed()
        {
            AssertAsync.Run(async () =>
            {
                var stream = new ScriptedDuplexStream();
                stream.Enqueue(Repeat(EarlyHints, Http11ResponseParser.Max1xxResponses + 1) + Ok);

                var ex = await CatchAsync(SendAsync(stream, Post(), new Http11RequestWriteState()));

                Assert.IsInstanceOf<Http11ResponseException>(ex);
            }, Guard);
        }

        [Test]
        public void Expect_100ThenBody_SendsBodyAfterContinueAndReturnsFinalHead()
        {
            AssertAsync.Run(async () =>
            {
                var stream = new ScriptedDuplexStream();
                stream.Enqueue(Continue);
                string headOnly = null;
                // The final response exists only once the body went out (second flush).
                stream.OnFlush = (s, flushes) =>
                {
                    if (flushes == 1)
                        headOnly = s.WrittenText;
                    else if (flushes == 2)
                        s.Enqueue(Ok);
                };
                var request = Post().WithExpectContinue();
                var writeState = new Http11RequestWriteState();

                using var head = await SendAsync(stream, request, writeState);

                Assert.AreEqual((int)HttpStatusCode.OK, head.StatusCode);
                Assert.IsTrue(head.KeepAlive);
                StringAssert.Contains("Expect: 100-continue", headOnly);
                StringAssert.EndsWith("\r\n\r\n", headOnly);
                Assert.AreEqual(headOnly + Body, stream.WrittenText);
                Assert.IsTrue(writeState.HasCommittedBodyBytes);
                Assert.AreEqual(0, stream.AbortCallbacks, "a successful exchange never aborts the connection");
                Assert.AreEqual(0, stream.DisposeCount);
            }, Guard);
        }

        [Test]
        public void Expect_FinalHeadBefore100_SkipsBodyAndClosesConnection()
        {
            AssertAsync.Run(async () =>
            {
                var stream = new ScriptedDuplexStream();
                stream.Enqueue("HTTP/1.1 413 Content Too Large\r\nContent-Length: 0\r\n\r\n");
                var writeState = new Http11RequestWriteState();

                using var head = await SendAsync(stream, Post().WithExpectContinue(), writeState);

                Assert.AreEqual(413, (int)head.StatusCode);
                // RFC 9110 Section 10.1.1: the server may still read the declared body, so the
                // connection cannot carry another request.
                Assert.IsFalse(head.KeepAlive);
                StringAssert.EndsWith("\r\n\r\n", stream.WrittenText);
                StringAssert.DoesNotContain(Body, stream.WrittenText);
                Assert.IsFalse(writeState.HasCommittedBodyBytes);
            }, Guard);
        }

        [Test]
        public void Expect_417BeforeBody_IsReturnedForTheRepeatWithoutExpect()
        {
            AssertAsync.Run(async () =>
            {
                var stream = new ScriptedDuplexStream();
                stream.Enqueue("HTTP/1.1 417 Expectation Failed\r\nContent-Length: 0\r\n\r\n");
                var request = Post().WithExpectContinue();
                var writeState = new Http11RequestWriteState();

                using var head = await SendAsync(stream, request, writeState);

                Assert.AreEqual((int)HttpStatusCode.ExpectationFailed, head.StatusCode);
                Assert.IsFalse(head.KeepAlive);
                StringAssert.DoesNotContain(Body, stream.WrittenText);
                // The transport's 417 rule (RFC 9110 Section 10.1.1) applies to the exchange's head.
                Assert.IsTrue(RawSocketTransport.ShouldRetryWithoutExpectation(head, request, writeState));
            }, Guard);
        }

        [Test]
        public void Expect_100ThenBodyWriteFails_NonSuccessFinalHeadIsReturned()
        {
            AssertAsync.Run(async () =>
            {
                var stream = new ScriptedDuplexStream();
                // The 100 and the server's rejection are both on the wire before the body write breaks.
                stream.Enqueue(Continue + "HTTP/1.1 413 Content Too Large\r\nContent-Length: 0\r\n\r\n");
                var writeFailure = new IOException("broken pipe", new SocketException((int)SocketError.ConnectionReset));
                stream.FailWritesAfterFlushes(1, writeFailure);
                var context = new RequestContext(Post());

                using var head = await SendAsync(stream, Post().WithExpectContinue(), new Http11RequestWriteState(), context);

                Assert.AreEqual(413, (int)head.StatusCode);
                Assert.IsFalse(head.KeepAlive);
                Assert.IsTrue(HasEvent(context, "TransportExpectContinueBodySendFailed"));
            }, Guard);
        }

        [Test]
        public void Expect_100ThenBodyWriteFails_SuccessHeadSurfacesTheSendFailure()
        {
            AssertAsync.Run(async () =>
            {
                var stream = new ScriptedDuplexStream();
                stream.Enqueue(Continue + Ok);
                var writeFailure = new IOException("broken pipe", new SocketException((int)SocketError.ConnectionReset));
                stream.FailWritesAfterFlushes(1, writeFailure);

                var ex = await CatchAsync(SendAsync(stream, Post().WithExpectContinue(), new Http11RequestWriteState()));

                // A 2xx cannot vouch for a request whose body did not go out: the send failure wins.
                Assert.IsTrue(ChainContains(ex, writeFailure), "Expected the body write failure, got " + ex);
            }, Guard);
        }

        [Test]
        public void Expect_No100BeforeTimeout_SendsBodyAndReturnsFinalHead()
        {
            AssertAsync.Run(async () =>
            {
                var stream = new ScriptedDuplexStream();
                stream.OnFlush = (s, flushes) =>
                {
                    if (flushes == 2)
                        s.Enqueue(Ok);
                };
                var writeState = new Http11RequestWriteState();

                // The head read stays pending until the body was flushed, so only the wait can end.
                using var head = await SendAsync(
                    stream,
                    Post().WithExpectContinue(),
                    writeState,
                    expectContinueTimeoutMs: 1);

                Assert.AreEqual((int)HttpStatusCode.OK, head.StatusCode);
                Assert.IsTrue(head.KeepAlive);
                StringAssert.EndsWith("\r\n\r\n" + Body, stream.WrittenText);
            }, Guard);
        }

        [Test]
        public void Expect_InterimResponsesAreCountedAcrossThe100()
        {
            AssertAsync.Run(async () =>
            {
                int max = Http11ResponseParser.Max1xxResponses;

                // max - 1 hints, the 100 (one more interim) and the final head: exactly at the bound.
                var atBound = new ScriptedDuplexStream();
                atBound.Enqueue(Repeat(EarlyHints, max - 1) + Continue + Ok);
                using (var head = await SendAsync(atBound, Post().WithExpectContinue(), new Http11RequestWriteState()))
                    Assert.AreEqual((int)HttpStatusCode.OK, head.StatusCode);

                // One more interim after the 100 crosses it: the count carries into the final head read.
                var overBound = new ScriptedDuplexStream();
                overBound.Enqueue(Repeat(EarlyHints, max - 1) + Continue + EarlyHints + Ok);
                var ex = await CatchAsync(SendAsync(overBound, Post().WithExpectContinue(), new Http11RequestWriteState()));
                Assert.IsInstanceOf<Http11ResponseException>(ex);
            }, Guard);
        }

        [Test]
        public void Expect_InterimFloodBefore100_FailsAsMalformed()
        {
            AssertAsync.Run(async () =>
            {
                var stream = new ScriptedDuplexStream();
                stream.Enqueue(Repeat(EarlyHints, Http11ResponseParser.Max1xxResponses + 1));

                var ex = await CatchAsync(SendAsync(stream, Post().WithExpectContinue(), new Http11RequestWriteState()));

                Assert.IsInstanceOf<Http11ResponseException>(ex);
                StringAssert.DoesNotContain(Body, stream.WrittenText);
            }, Guard);
        }

        [Test]
        public void FirstByteWatchdog_SilentConnection_FailsAsIOException()
        {
            AssertAsync.Run(async () =>
            {
                var stream = new ScriptedDuplexStream();

                // Nothing is ever enqueued: only the watchdog (closing the stream) ends the head read.
                var ex = await CatchAsync(SendAsync(
                    stream,
                    Post(),
                    new Http11RequestWriteState(),
                    firstByteTimeout: TimeSpan.FromMilliseconds(50)));

                Assert.IsInstanceOf<IOException>(ex);
                StringAssert.Contains("Reused connection", ex.Message);
                Assert.IsTrue(Http11Failure.IsConnectionFailure(ex), "the stale-connection retry must see it");
                // The reader also races the read against the token, so the exception alone does not
                // prove the close: Mono/IL2CPP reads ignore the token and only the abort ends them (#47).
                Assert.AreEqual(1, stream.AbortCallbacks, "the watchdog closes the connection once");
                Assert.AreSame(stream, stream.LastAbortState, "the callback gets the ConnectionState");
            }, Guard);
        }

        [Test]
        public void FirstByteWatchdog_WithoutAbortCallback_DisposesStream()
        {
            AssertAsync.Run(async () =>
            {
                var stream = new ScriptedDuplexStream();

                var ex = await CatchAsync(SendAsync(
                    stream,
                    Post(),
                    new Http11RequestWriteState(),
                    firstByteTimeout: TimeSpan.FromMilliseconds(50),
                    useAbortCallback: false));

                Assert.IsInstanceOf<IOException>(ex);
                Assert.AreEqual(0, stream.AbortCallbacks);
                Assert.GreaterOrEqual(stream.DisposeCount, 1, "a null AbortConnection disposes the stream");
            }, Guard);
        }

        private static UHttpRequest Post() =>
            new UHttpRequest(HttpMethod.POST, new Uri("http://example.test/upload")).WithBody(Body);

        private static async Task<ParsedResponseHead> SendAsync(
            ScriptedDuplexStream stream,
            UHttpRequest request,
            Http11RequestWriteState writeState,
            RequestContext context = null,
            int expectContinueTimeoutMs = 30000,
            TimeSpan firstByteTimeout = default,
            bool useAbortCallback = true)
        {
            using var deadline = new RequestDeadline(
                Timeout.InfiniteTimeSpan, CancellationToken.None, CancellationToken.None);
            var options = new Http11ExchangeOptions(
                new StreamingOptions { ExpectContinueTimeoutMs = expectContinueTimeoutMs },
                firstByteTimeout,
                useAbortCallback ? static state => ((ScriptedDuplexStream)state).AbortFromCallback(state) : null,
                useAbortCallback ? stream : null,
                deadline: deadline);
            return await Http11ExchangeRunner.SendAsync(
                stream,
                new BufferedStreamReader(stream),
                request,
                options,
                context ?? new RequestContext(request),
                writeState,
                deadline.Token);
        }

        private static async Task<Exception> CatchAsync(Task<ParsedResponseHead> pending)
        {
            try
            {
                using var head = await pending;
            }
            catch (Exception ex)
            {
                return ex;
            }

            Assert.Fail("Expected the exchange to fail.");
            return null;
        }

        private static async Task<string> ReadAllAsync(IResponseBodySource body)
        {
            var buffer = new byte[16];
            var text = new StringBuilder();
            int read;
            while ((read = await body.ReadAsync(buffer, CancellationToken.None)) > 0)
                text.Append(Encoding.ASCII.GetString(buffer, 0, read));
            return text.ToString();
        }

        private static string Repeat(string value, int count)
        {
            var builder = new StringBuilder();
            for (int i = 0; i < count; i++)
                builder.Append(value);
            return builder.ToString();
        }

        private static bool HasEvent(RequestContext context, string name)
        {
            foreach (var e in context.Timeline)
            {
                if (e.Name == name)
                    return true;
            }

            return false;
        }

        private static bool ChainContains(Exception ex, Exception expected)
        {
            for (var current = ex; current != null; current = current.InnerException)
            {
                if (ReferenceEquals(current, expected))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// A connection in memory: writes are recorded, reads return what the test enqueued and wait
        /// (ignoring the token, like a Mono or IL2CPP socket read) until more arrives or
        /// <see cref="Abort"/> closes the stream.
        /// </summary>
        internal sealed class ScriptedDuplexStream : Stream
        {
            private readonly object _gate = new object();
            private readonly Queue<byte[]> _incoming = new Queue<byte[]>();
            private readonly MemoryStream _written = new MemoryStream();
            private byte[] _current;
            private int _currentOffset;
            private TaskCompletionSource<bool> _dataArrived;
            private bool _aborted;
            private int _flushes;
            private int _abortCallbacks;
            private int _disposeCount;
            private object _lastAbortState;
            private int _failWritesAfterFlushes = -1;
            private Exception _writeFailure;

            /// <summary>Runs after each flush with the flush count (1-based).</summary>
            public Action<ScriptedDuplexStream, int> OnFlush;

            public string WrittenText
            {
                get
                {
                    lock (_gate)
                        return Encoding.ASCII.GetString(_written.ToArray());
                }
            }

            public void Enqueue(string ascii)
            {
                TaskCompletionSource<bool> waiter;
                lock (_gate)
                {
                    _incoming.Enqueue(Encoding.ASCII.GetBytes(ascii));
                    waiter = _dataArrived;
                    _dataArrived = null;
                }

                waiter?.TrySetResult(true);
            }

            public void FailWritesAfterFlushes(int flushes, Exception failure)
            {
                lock (_gate)
                {
                    _failWritesAfterFlushes = flushes;
                    _writeFailure = failure;
                }
            }

            /// <summary>Times <see cref="Http11ExchangeOptions.AbortConnection"/> ran.</summary>
            public int AbortCallbacks => Volatile.Read(ref _abortCallbacks);

            /// <summary>The state the last abort callback received.</summary>
            public object LastAbortState => Volatile.Read(ref _lastAbortState);

            /// <summary>Times the stream was disposed.</summary>
            public int DisposeCount => Volatile.Read(ref _disposeCount);

            public void AbortFromCallback(object state)
            {
                Volatile.Write(ref _lastAbortState, state);
                Interlocked.Increment(ref _abortCallbacks);
                Abort();
            }

            public void Abort()
            {
                TaskCompletionSource<bool> waiter;
                lock (_gate)
                {
                    _aborted = true;
                    waiter = _dataArrived;
                    _dataArrived = null;
                }

                waiter?.TrySetResult(true);
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                ReadCoreAsync(new Memory<byte>(buffer, offset, count)).AsTask();

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                ReadCoreAsync(buffer);

            private async ValueTask<int> ReadCoreAsync(Memory<byte> buffer)
            {
                while (true)
                {
                    Task wait;
                    lock (_gate)
                    {
                        if (_aborted)
                            throw new IOException("The scripted connection was closed.");

                        if (_current == null && _incoming.Count > 0)
                        {
                            _current = _incoming.Dequeue();
                            _currentOffset = 0;
                        }

                        if (_current != null)
                        {
                            int n = Math.Min(buffer.Length, _current.Length - _currentOffset);
                            _current.AsSpan(_currentOffset, n).CopyTo(buffer.Span);
                            _currentOffset += n;
                            if (_currentOffset == _current.Length)
                                _current = null;
                            return n;
                        }

                        _dataArrived ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        wait = _dataArrived.Task;
                    }

                    await wait.ConfigureAwait(false);
                }
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                WriteCore(new ReadOnlySpan<byte>(buffer, offset, count));
                return Task.CompletedTask;
            }

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                WriteCore(buffer.Span);
                return default;
            }

            public override void Write(byte[] buffer, int offset, int count) =>
                WriteCore(new ReadOnlySpan<byte>(buffer, offset, count));

            private void WriteCore(ReadOnlySpan<byte> data)
            {
                lock (_gate)
                {
                    if (_aborted)
                        throw new IOException("The scripted connection was closed.");
                    if (_failWritesAfterFlushes >= 0 && _flushes >= _failWritesAfterFlushes)
                        throw _writeFailure;
                    _written.Write(data.ToArray(), 0, data.Length);
                }
            }

            public override Task FlushAsync(CancellationToken cancellationToken)
            {
                Flush();
                return Task.CompletedTask;
            }

            public override void Flush()
            {
                int flushes;
                lock (_gate)
                    flushes = ++_flushes;
                OnFlush?.Invoke(this, flushes);
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    Interlocked.Increment(ref _disposeCount);
                    Abort();
                }
                base.Dispose(disposing);
            }
        }
    }
}
