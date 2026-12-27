using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Http1;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// #1176: <see cref="BufferedStreamReader.Dispose"/> may run on another
    /// thread while a reader method still copies out of (or reads into) the reader's buffers. The
    /// buffers must not go back to the pool before that method is done, so it never touches an array
    /// another renter owns, and they must still be released exactly once. Each test disposes the
    /// reader from inside a running method (a test seam or the stream's own read), so the
    /// interleaving is deterministic.
    /// </summary>
    [TestFixture]
    public class BufferedStreamReaderDisposeTests
    {
        private const int ReaderBufferBytes = 4096;

        // The pool counters below are process-wide (#1988).
        [SetUp]
        public void DrainFinalizers()
        {
            PoolLeakCheck.DrainFinalizers();
        }

        [Test]
        public void Dispose_DuringBufferedCopy_LeavesTheBufferToTheReadUntilItEnds()
        {
            AssertAsync.Run(async () =>
            {
                var payload = Encoding.ASCII.GetBytes("0123456789");
                var reader = new BufferedStreamReader(new MemoryStream(payload, writable: false));
                reader.BeginBody();
                byte[] otherRenter = null;
                try
                {
                    var one = new byte[1];
                    Assert.AreEqual(1, await reader.ReadAsync(one, CancellationToken.None));
                    Assert.AreEqual((byte)'0', one[0]);
                    Assert.IsTrue(reader.HasBufferedData, "the rest of the payload must be buffered");

                    var before = ByteArrayPool.GetDiagnostics();
                    long returnedInsideTheCopy = -1;
                    reader.BeforeBufferedCopyForTest = () =>
                    {
                        // Another thread closes the body between the reader's checks and its copy.
                        reader.Dispose();
                        returnedInsideTheCopy = ByteArrayPool.GetDiagnostics().ReturnCount - before.ReturnCount;

                        // Another request rents the same bucket and fills it, as the issue describes.
                        otherRenter = ByteArrayPool.Rent(ReaderBufferBytes);
                        for (int i = 0; i < otherRenter.Length; i++)
                            otherRenter[i] = 0xEE;
                    };

                    var copied = new byte[4];
                    int read = await reader.ReadAsync(copied, CancellationToken.None);

                    Assert.AreEqual(0, returnedInsideTheCopy,
                        "Dispose returned the reader's buffer to the pool while a copy still read it");
                    Assert.AreEqual(4, read);
                    Assert.AreEqual("1234", Encoding.ASCII.GetString(copied, 0, read),
                        "the copy read bytes of another renter's array");

                    var after = ByteArrayPool.GetDiagnostics();
                    Assert.AreEqual(1, after.ReturnCount - before.ReturnCount,
                        "the read's exit returns the buffer exactly once");
                    Assert.AreEqual(0, after.AbandonCount - before.AbandonCount);

                    // Disposed: a later read refuses to touch the released buffer, a second Dispose
                    // releases nothing.
                    reader.BeforeBufferedCopyForTest = null;
                    Assert.IsInstanceOf<ObjectDisposedException>(
                        await CaptureAsync(() => reader.ReadAsync(copied, CancellationToken.None).AsTask()));
                    reader.Dispose();
                    Assert.AreEqual(1, ByteArrayPool.GetDiagnostics().ReturnCount - before.ReturnCount);
                }
                finally
                {
                    reader.Dispose();
                    if (otherRenter != null)
                        ByteArrayPool.Return(otherRenter);
                }
            });
        }

        [Test]
        public void Dispose_DuringLineRead_KeepsTheBufferOutOfThePool()
        {
            AssertAsync.Run(async () =>
            {
                BufferedStreamReader reader = null;
                long returnedWhileReading = -1;
                long returnsBefore = 0;
                var stream = new ScriptedStream(
                    Encoding.ASCII.GetBytes("HTTP/1.1 2"),
                    Encoding.ASCII.GetBytes("00 OK\r\n"),
                    beforeSecondRead: () =>
                    {
                        // The second read fills the reader's buffer; Dispose races it from "another thread".
                        reader.Dispose();
                        returnedWhileReading = ByteArrayPool.GetDiagnostics().ReturnCount - returnsBefore;
                    });

                long activeBefore = ByteArrayPool.GetDiagnostics().ActiveCount;
                reader = new BufferedStreamReader(stream);
                returnsBefore = ByteArrayPool.GetDiagnostics().ReturnCount;
                long abandonsBefore = ByteArrayPool.GetDiagnostics().AbandonCount;

                // The head read fails like a body read that Dispose overtakes (#656, #120).
                Assert.IsInstanceOf<ObjectDisposedException>(
                    await CaptureAsync(() => reader.ReadLineAsync(CancellationToken.None, 8192).AsTask()));

                Assert.AreEqual(0, returnedWhileReading,
                    "Dispose returned the reader's buffer while the stream read still wrote into it");
                Assert.AreEqual(1, ByteArrayPool.GetDiagnostics().AbandonCount - abandonsBefore,
                    "the buffer the read wrote into goes to the GC");
                Assert.AreEqual(activeBefore, ByteArrayPool.GetDiagnostics().ActiveCount,
                    "the reader's buffer (and the line accumulator) are released once the read ends");

                reader.Dispose();
                Assert.AreEqual(activeBefore, ByteArrayPool.GetDiagnostics().ActiveCount);
                Assert.IsInstanceOf<ObjectDisposedException>(
                    await CaptureAsync(() => reader.ReadLineAsync(CancellationToken.None, 8192).AsTask()));
            });
        }

        [Test]
        public void Dispose_DuringLineDecoding_DefersTheReturnUntilTheLineIsDecoded()
        {
            AssertAsync.Run(async () =>
            {
                var reader = new BufferedStreamReader(
                    new MemoryStream(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\n"), writable: false));
                var before = ByteArrayPool.GetDiagnostics();
                long returnedWhileDecoding = -1;

                var line = await reader.ReadLinesAsync<string>(
                    null,
                    (ref string state, byte[] source, int offset, int length, int maxLength) =>
                    {
                        reader.Dispose();
                        returnedWhileDecoding = ByteArrayPool.GetDiagnostics().ReturnCount - before.ReturnCount;
                        state = Encoding.ASCII.GetString(source, offset, length);
                        return true;
                    },
                    CancellationToken.None,
                    8192);

                Assert.AreEqual(0, returnedWhileDecoding, "Dispose returned the buffer while a line was decoded from it");
                Assert.AreEqual("HTTP/1.1 200 OK\r\n", line);
                var after = ByteArrayPool.GetDiagnostics();
                Assert.AreEqual(1, after.ReturnCount - before.ReturnCount, "the read's exit returns the buffer once");
                Assert.AreEqual(0, after.AbandonCount - before.AbandonCount);
            });
        }

        [Test]
        public void Dispose_WithNoReadRunning_ReturnsTheBufferOnce()
        {
            AssertAsync.Run(async () =>
            {
                var reader = new BufferedStreamReader(
                    new MemoryStream(Encoding.ASCII.GetBytes("ab"), writable: false));
                reader.BeginBody();
                var one = new byte[1];
                Assert.AreEqual(1, await reader.ReadAsync(one, CancellationToken.None));

                var before = ByteArrayPool.GetDiagnostics();
                reader.Dispose();
                reader.Dispose();
                var after = ByteArrayPool.GetDiagnostics();
                Assert.AreEqual(1, after.ReturnCount - before.ReturnCount);
                Assert.AreEqual(0, after.AbandonCount - before.AbandonCount);
            });
        }

        [Test]
        public void Dispose_DuringPendingRacedHeadRead_AbandonsTheBufferAtOnce()
        {
            AssertAsync.Run(async () =>
            {
                // A head-phase read raced against its token (#293) that the platform never ends: Dispose
                // must leave the buffer to the GC right away, not wait for the token or the socket
                // (ActiveCount is the soak harness's leak oracle).
                var stream = new NeverEndingStream();
                long activeBefore = ByteArrayPool.GetDiagnostics().ActiveCount;
                var reader = new BufferedStreamReader(stream);
                using (var cts = new CancellationTokenSource())
                {
                    var lineTask = reader.ReadLineAsync(cts.Token, 8192).AsTask();
                    Assert.IsTrue(stream.ReadStarted, "the head read must be pending in the stream");
                    Assert.IsFalse(lineTask.IsCompleted);

                    var before = ByteArrayPool.GetDiagnostics();
                    reader.Dispose();
                    var after = ByteArrayPool.GetDiagnostics();

                    Assert.AreEqual(1, after.AbandonCount - before.AbandonCount,
                        "a pending raced head read keeps the buffer: it goes to the GC");
                    Assert.AreEqual(0, after.ReturnCount - before.ReturnCount);
                    Assert.AreEqual(activeBefore, after.ActiveCount,
                        "Dispose released the reader's buffer at once");

                    // Dispose settled the read (#120): the later cancel changes nothing.
                    cts.Cancel();
                    Assert.IsInstanceOf<ObjectDisposedException>(await CaptureAsync(() => lineTask));

                    var end = ByteArrayPool.GetDiagnostics();
                    Assert.AreEqual(after.ReturnCount, end.ReturnCount, "the read's exit releases nothing again");
                    Assert.AreEqual(after.AbandonCount, end.AbandonCount);
                    Assert.AreEqual(activeBefore, end.ActiveCount);
                }

                // The abandoned socket read ends later; its end disposes the stream.
                stream.Complete();
            });
        }

        private static async Task<Exception> CaptureAsync(Func<Task> operation)
        {
            try
            {
                await operation().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return ex;
            }

            return null;
        }

        // Its read stays pending until Complete, like a socket read the platform never ends (#293).
        private sealed class NeverEndingStream : Stream
        {
            private readonly TaskCompletionSource<int> _read =
                new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

            public bool ReadStarted { get; private set; }

            public void Complete() => _read.TrySetResult(0);

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                ReadStarted = true;
                return _read.Task;
            }

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        // Returns its two chunks from two reads (synchronously), running a callback before the second.
        private sealed class ScriptedStream : Stream
        {
            private readonly byte[] _first;
            private readonly byte[] _second;
            private readonly Action _beforeSecondRead;
            private int _reads;

            public ScriptedStream(byte[] first, byte[] second, Action beforeSecondRead)
            {
                _first = first;
                _second = second;
                _beforeSecondRead = beforeSecondRead;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                byte[] chunk;
                switch (_reads++)
                {
                    case 0:
                        chunk = _first;
                        break;
                    case 1:
                        _beforeSecondRead();
                        chunk = _second;
                        break;
                    default:
                        return 0;
                }

                int n = Math.Min(count, chunk.Length);
                Buffer.BlockCopy(chunk, 0, buffer, offset, n);
                return n;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                Task.FromResult(Read(buffer, offset, count));

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
