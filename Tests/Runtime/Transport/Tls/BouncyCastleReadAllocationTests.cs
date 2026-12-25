#if NETCOREAPP
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// #911: a read whose plaintext the engine already decrypted allocates nothing, through either overload
    /// and in unoptimized code too (the unit job's shadow build, Test Runner players). Compiled for .NET only,
    /// where the per-thread counter is exact. Each test reads from one record, so every measured read
    /// completes synchronously on the calling thread.
    /// </summary>
    [TestFixture]
    public class BouncyCastleReadAllocationTests
    {
        private const int RecordBytes = 16384;
        private const int FramePayloadBytes = 16;

        [TestCase(false)]
        [TestCase(true)]
        public void ReadAsync_OfDecryptedData_AllocatesNothing(bool memoryOverload)
        {
            RunOverOneRecord(new byte[RecordBytes], secure =>
            {
                var buffer = new byte[FramePayloadBytes];
                long bytes = ThreadAllocations.PerRun(() =>
                {
                    if (memoryOverload)
                    {
                        var read = secure.ReadAsync(buffer.AsMemory());
                        if (!read.IsCompletedSuccessfully || read.Result != buffer.Length)
                            throw new InvalidOperationException("The read must complete synchronously and fill the buffer.");
                    }
                    else
                    {
                        var read = secure.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None);
                        if (!read.IsCompletedSuccessfully || read.Result != buffer.Length)
                            throw new InvalidOperationException("The read must complete synchronously and fill the buffer.");
                    }
                });

                TestContext.WriteLine($"[#911] bytes per decrypted read, {(memoryOverload ? "Memory" : "byte[]")} overload: {bytes}");
                Assert.AreEqual(0, bytes, "bytes allocated per read");
            });
        }

        [Test]
        public void Http2FrameRead_OfDecryptedData_AllocatesNothing()
        {
            // DATA frames of 16 bytes on stream 1, back to back in one record.
            const int FrameBytes = Http2Constants.FrameHeaderSize + FramePayloadBytes;
            var record = new byte[RecordBytes / FrameBytes * FrameBytes];
            for (int i = 0; i < record.Length; i += FrameBytes)
            {
                record[i + 2] = FramePayloadBytes;
                record[i + 8] = 1;
            }

            RunOverOneRecord(record, secure =>
            {
                var codec = new Http2FrameCodec(secure);
                long bytes = ThreadAllocations.PerRun(() =>
                {
                    Http2FrameReadLease lease;
                    while (!codec.TryReadFrame(RecordBytes, out lease))
                    {
                        var read = codec.ReadMoreAsync(CancellationToken.None);
                        if (!read.IsCompletedSuccessfully)
                            throw new InvalidOperationException("The read must complete synchronously.");
                        codec.CompleteRead(read.Result);
                    }

                    lease.Dispose();
                });

                TestContext.WriteLine($"[#911] bytes per HTTP/2 frame read over SAEA: {bytes}");
                Assert.AreEqual(0, bytes, "bytes allocated per frame");
            });
        }

        [Test]
        public void ReadAsync_ByteArray_CachedTasksKeepTheirCounts()
        {
            RunOverOneRecord(new byte[RecordBytes], secure =>
            {
                var buffer = new byte[64];
                var first = secure.ReadAsync(buffer, 0, 10, CancellationToken.None);
                var same = secure.ReadAsync(buffer, 0, 10, CancellationToken.None);
                var other = secure.ReadAsync(buffer, 0, 11, CancellationToken.None);
                var again = secure.ReadAsync(buffer, 0, 10, CancellationToken.None);

                Assert.AreEqual(10, AssertAsync.Wait(first));
                Assert.AreEqual(10, AssertAsync.Wait(same));
                Assert.AreEqual(11, AssertAsync.Wait(other));
                Assert.AreEqual(10, AssertAsync.Wait(again));
                Assert.AreSame(first, same, "Equal synchronous results share one task.");
            });
        }

        // The server sends `record` after the client's first byte; the client's first read decrypts all of it.
        private static void RunOverOneRecord(byte[] record, Action<Stream> section)
        {
            const int SyncBytes = 1;
            var payload = new byte[SyncBytes + record.Length];
            Assert.LessOrEqual(record.Length, RecordBytes);
            Buffer.BlockCopy(record, 0, payload, SyncBytes, record.Length);
            int first = Math.Min(payload.Length, RecordBytes);

            BouncyCastleStreamHarness.RunWithServer(
                stream =>
                {
                    stream.Write(payload, 0, first);
                    stream.Flush();
                    BouncyCastleStreamHarness.Drain(stream);
                },
                async (provider, port) =>
                {
                    var channel = await BouncyCastleStreamHarness.ConnectSaeaAsync(port);
                    using var secure = await BouncyCastleStreamHarness.HandshakeAsync(provider, new SocketChannelStream(channel));
                    Assert.AreEqual(1, await secure.ReadAsync(new byte[SyncBytes], 0, SyncBytes));
                    section(secure);
                });
        }
    }
}
#endif
