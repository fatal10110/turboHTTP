using System;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// #909: the two ciphertext buffers of a BouncyCastle TLS stream come from the pool and are returned
    /// exactly once on every path; an array that an unfinished inner read or write still uses is never returned.
    /// The counters are process-wide, so no test here runs other pooled work. The test assembly does not
    /// reference the BouncyCastle assembly, hence the reflection.
    /// </summary>
    [TestFixture]
    public class BouncyCastleBufferPoolTests
    {
        private const int SettleMs = 20000;

        private static readonly byte[] Payload = Encoding.ASCII.GetBytes("plaintext that must not reach the pool");

        private PoolCounters _begin;

        [SetUp]
        public void SetUp()
        {
            _begin = PoolLeakCheck.Begin();
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Dispose_ReturnsBothBuffersOnce_AndClearsPlaintext(bool async)
        {
            RunWithServer(SendPayload, async (provider, port) =>
            {
                var secure = await BouncyCastleStreamHarness.HandshakeAsync(provider, await BouncyCastleLoopbackServer.ConnectAsync(port));
                var received = new byte[Payload.Length];
                await BouncyCastleLoopbackServer.ReadExactAsync(secure, received, received.Length);
                CollectionAssert.AreEqual(Payload, received);
                Assert.AreEqual(2, Outstanding, "The read and the write buffer are rented.");
                byte[] readBuffer = BufferOf(secure, "_readBuffer");
                long clearedBefore = ByteArrayPool.GetDiagnostics().ClearOnReturnCount;

                if (async)
                    await secure.DisposeAsync();
                else
                    secure.Dispose();
                await UntilOutstanding(0, "Both buffers must be returned.");

                // The engine decrypts a record that arrives alone in place, so the read buffer held the payload.
                // Not compared with zeros: the server in this process may already rent the returned array.
                Assert.AreEqual(1, ByteArrayPool.GetDiagnostics().ClearOnReturnCount - clearedBefore,
                    "The read buffer, and only it, is cleared on return.");
                Assert.AreEqual(-1, readBuffer.AsSpan().IndexOf(Payload), "The payload must not stay in the array.");

                secure.Dispose();
                await secure.DisposeAsync();
                Assert.AreEqual(0, Outstanding, "A second disposal must not return a buffer again.");
                Assert.AreEqual(0, Abandoned, "No buffer may be given up.");
            });
        }

        [Test]
        public void FailedHandshake_ReturnsBothBuffers()
        {
            var provider = BouncyCastleStreamHarness.GetProvider();
            // Not a TLS record: the client fails the handshake with a fatal alert.
            using var server = BouncyCastleLoopbackServer.StartRaw(stream =>
            {
                var garbage = Encoding.ASCII.GetBytes("HTTP/1.1 400 Bad Request\r\n\r\n");
                stream.Write(garbage, 0, garbage.Length);
                BouncyCastleStreamHarness.Drain(stream);
            });

            AssertAsync.Run(async () =>
            {
                var inner = await BouncyCastleLoopbackServer.ConnectAsync(server.Port);
                Exception failure = null;
                try
                {
                    await BouncyCastleStreamHarness.HandshakeAsync(provider, inner);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }

                Assert.IsNotNull(failure, "The handshake must fail.");
                await UntilOutstanding(0, "A failed handshake must return its buffers.");
                Assert.AreEqual(0, Abandoned, "No buffer may be given up.");
            });
        }

        [Test]
        public void Dispose_DuringInnerRead_ReturnsTheReadBufferOnlyWhenTheReadEnds()
        {
            RunWithServer(BouncyCastleStreamHarness.Drain, async (provider, port) =>
            {
                var (secure, inner) = await ConnectHeldAsync(provider, port, Timeout.InfiniteTimeSpan);
                inner.HoldReads();
                var read = secure.ReadAsync(new byte[16], 0, 16, CancellationToken.None);
                await BouncyCastleStreamHarness.AwaitBounded(inner.ReadEntered, "The read must reach the inner stream.");

                secure.Dispose();
                await UntilOutstanding(1, "Only the idle write buffer may be returned while the read is in flight.");
                Assert.IsNotNull(BufferOf(secure, "_readBuffer"), "The read still owns its buffer.");

                inner.EndRead();
                await AssertFails(read);
                await UntilOutstanding(0, "The read must return its buffer when it ends.");
                Assert.AreEqual(0, Abandoned, "No buffer may be given up.");
            });
        }

        [Test]
        public void Dispose_DuringInnerWrite_ReturnsTheWriteBufferOnlyWhenTheWriteEnds()
        {
            RunWithServer(BouncyCastleStreamHarness.Drain, async (provider, port) =>
            {
                var (secure, inner) = await ConnectHeldAsync(provider, port, Timeout.InfiniteTimeSpan);
                inner.HoldWrites();
                var write = secure.WriteAsync(Payload, 0, Payload.Length, CancellationToken.None);
                await BouncyCastleStreamHarness.AwaitBounded(inner.WriteEntered, "The write must reach the inner stream.");

                secure.Dispose();
                await UntilOutstanding(1, "Only the idle read buffer may be returned while the write is in flight.");
                Assert.IsNotNull(BufferOf(secure, "_writeBuffer"), "The write still owns its buffer.");

                inner.EndWrite();
                await AssertFails(write);
                await UntilOutstanding(0, "The write must return its buffer when it ends.");
                Assert.AreEqual(0, Abandoned, "No buffer may be given up.");
            });
        }

        [Test]
        public void Dispose_DuringInnerReadThatDoesNotEnd_AbandonsTheReadBufferOnce()
        {
            RunWithServer(BouncyCastleStreamHarness.Drain, async (provider, port) =>
            {
                var (secure, inner) = await ConnectHeldAsync(provider, port, TimeSpan.FromMilliseconds(1));
                inner.HoldReads();
                var read = secure.ReadAsync(new byte[16], 0, 16, CancellationToken.None);
                await BouncyCastleStreamHarness.AwaitBounded(inner.ReadEntered, "The read must reach the inner stream.");

                secure.Dispose();
                await UntilOutstanding(0, "The buffer of a read that does not end must be given up at the bound.");
                Assert.AreEqual(1, Abandoned, "Only the read buffer is given up.");

                inner.EndRead();
                await AssertFails(read);
                Assert.AreEqual(0, Outstanding, "An abandoned buffer must not be returned too.");
                Assert.AreEqual(1, Abandoned);
            });
        }

        [Test]
        public void AbandonedHandshake_GivesUpTheBufferOfItsStuckRead()
        {
            RunWithServer(BouncyCastleStreamHarness.Drain, async (provider, port) =>
            {
                var inner = new HeldStream(await BouncyCastleLoopbackServer.ConnectAsync(port));
                inner.HoldReads();
                try
                {
                    using var cts = new CancellationTokenSource();
                    var wrap = provider.WrapAsync(inner, "localhost", Array.Empty<string>(), cts.Token);
                    await BouncyCastleStreamHarness.AwaitBounded(inner.ReadEntered, "The handshake must read the ServerHello.");
                    cts.Cancel();
                    await AssertFails(wrap);

                    await UntilOutstanding(0, "An abandoned handshake must not keep pooled buffers.");
                    Assert.AreEqual(1, Abandoned, "Only the buffer of the pending read is given up.");
                }
                finally
                {
                    inner.EndRead();
                }
            });
        }

        [Test]
        public void Dispose_RacingReadsAndWrites_ReturnsEveryBuffer()
        {
            RunWithServer(BouncyCastleStreamHarness.Drain, async (provider, port) =>
            {
                for (int i = 0; i < 25; i++)
                {
                    var secure = await BouncyCastleStreamHarness.HandshakeAsync(
                        provider, await BouncyCastleLoopbackServer.ConnectAsync(port));
                    var read = Task.Run(() => secure.ReadAsync(new byte[16], 0, 16, CancellationToken.None));
                    var write = Task.Run(async () =>
                    {
                        while (true)
                            await secure.WriteAsync(new byte[20000], 0, 20000, CancellationToken.None);
                    });
                    await Task.WhenAll(
                        Task.Run(() => secure.Dispose()), AssertFails(read), AssertFails(write));
                }

                await UntilOutstanding(0, "Every buffer must be returned whatever the order of dispose and I/O.");
                Assert.AreEqual(0, Abandoned, "Every I/O ended, so no buffer may be given up.");
            });
        }

        [Test]
        public void NonArrayMemory_RoundTrips_AndReturnsItsScratchBuffers()
        {
            RunWithServer(Echo, async (provider, port) =>
            {
                using var secure = await BouncyCastleStreamHarness.HandshakeAsync(
                    provider, await BouncyCastleLoopbackServer.ConnectAsync(port));
                using var source = new NonArrayMemory(Payload.Length);
                using var destination = new NonArrayMemory(Payload.Length);
                Payload.CopyTo(source.Memory);

                await secure.WriteAsync(source.Memory);
                for (int total = 0; total < Payload.Length;)
                {
                    int read = await secure.ReadAsync(destination.Memory.Slice(total));
                    Assert.Greater(read, 0, "end of stream");
                    total += read;
                }

                CollectionAssert.AreEqual(Payload, destination.Memory.ToArray());
                Assert.AreEqual(2, Outstanding, "Only the stream's two buffers stay rented.");
            });
        }

        [Test]
        public void SharedRandom_ConcurrentUse_NeverRepeatsOutput()
        {
            var provider = BouncyCastleStreamHarness.GetProvider();
            var getReseeded = provider.GetType()
                .GetNestedType("HandshakeRandom", BindingFlags.NonPublic)?
                .GetMethod("GetReseeded", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(getReseeded, "BouncyCastleTlsProvider.HandshakeRandom.GetReseeded not found.");
            var random = (Random)getReseeded.Invoke(null, null);
            Assert.AreSame(random, getReseeded.Invoke(null, null), "One generator is shared by every handshake.");

            var seen = new ConcurrentDictionary<string, bool>();
            Parallel.For(0, 8, _ =>
            {
                for (int i = 0; i < 2000; i++)
                {
                    if (i % 100 == 0)
                        getReseeded.Invoke(null, null); // a handshake starting next to the others
                    var bytes = new byte[32];
                    random.NextBytes(bytes);
                    if (!seen.TryAdd(Convert.ToBase64String(bytes), true))
                        throw new InvalidOperationException("Two callers received the same 32 bytes.");
                }
            });
            Assert.AreEqual(8 * 2000, seen.Count);
        }

        private long Outstanding => PoolCounters.Capture().ByteArrays - _begin.ByteArrays;

        private long Abandoned => PoolCounters.Capture().AbandonedByteArrays - _begin.AbandonedByteArrays;

        private Task UntilOutstanding(long count, string message) =>
            TestWait.UntilAsync(() => Outstanding == count, message, SettleMs);

        private static void RunWithServer(Action<Stream> handler, Func<ITlsProvider, int, Task> body) =>
            BouncyCastleStreamHarness.RunWithServer(handler, body);

        private static void SendPayload(Stream stream)
        {
            stream.Write(Payload, 0, Payload.Length);
            stream.Flush();
            BouncyCastleStreamHarness.Drain(stream);
        }

        private static void Echo(Stream stream)
        {
            var received = new byte[Payload.Length];
            BouncyCastleLoopbackServer.ReadExact(stream, received, received.Length);
            stream.Write(received, 0, received.Length);
            stream.Flush();
            BouncyCastleStreamHarness.Drain(stream);
        }

        private static async Task<(Stream Secure, HeldStream Inner)> ConnectHeldAsync(
            ITlsProvider provider, int port, TimeSpan bufferReleaseBound)
        {
            var inner = new HeldStream(await BouncyCastleLoopbackServer.ConnectAsync(port));
            var secure = await BouncyCastleStreamHarness.HandshakeAsync(provider, inner);
            var bound = secure.GetType().GetProperty("BufferReleaseBound", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(bound, "BouncyCastleTlsStream.BufferReleaseBound not found.");
            bound.SetValue(secure, bufferReleaseBound);
            return (secure, inner);
        }

        private static byte[] BufferOf(Stream secure, string name)
        {
            var field = secure.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(field, "BouncyCastleTlsStream." + name + " not found.");
            return (byte[])field.GetValue(secure);
        }

        private static async Task AssertFails(Task operation)
        {
            await BouncyCastleStreamHarness.AwaitBounded(
                operation.ContinueWith(static _ => { }, TaskScheduler.Default), "The operation must end.");
            Assert.IsTrue(operation.IsFaulted || operation.IsCanceled, "The operation must fail once the stream is disposed.");
            _ = operation.Exception;
        }

        private sealed class NonArrayMemory : System.Buffers.MemoryManager<byte>
        {
            private readonly byte[] _bytes;

            public NonArrayMemory(int length)
            {
                _bytes = new byte[length];
            }

            public override Span<byte> GetSpan() => _bytes;
            public override System.Buffers.MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
            public override void Unpin() { }
            protected override void Dispose(bool disposing) { }
        }

        /// <summary>
        /// Passes through until told to hold. A held read or write ends only when the test ends it, not at
        /// disposal: the Mono and IL2CPP socket behaviour of #344.
        /// </summary>
        private sealed class HeldStream : Stream
        {
            private readonly Stream _inner;
            private readonly TaskCompletionSource<int> _read = NewSource<int>();
            private readonly TaskCompletionSource<bool> _write = NewSource<bool>();
            private readonly TaskCompletionSource<bool> _readEntered = NewSource<bool>();
            private readonly TaskCompletionSource<bool> _writeEntered = NewSource<bool>();
            private int _holdReads;
            private int _holdWrites;

            public HeldStream(Stream inner)
            {
                _inner = inner;
            }

            public Task ReadEntered => _readEntered.Task;
            public Task WriteEntered => _writeEntered.Task;

            public void HoldReads() => Volatile.Write(ref _holdReads, 1);
            public void HoldWrites() => Volatile.Write(ref _holdWrites, 1);
            public void EndRead() => _read.TrySetResult(0);
            public void EndWrite() => _write.TrySetException(new ObjectDisposedException(nameof(HeldStream)));

            public override bool CanRead => true;
            public override bool CanWrite => true;
            public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                if (Volatile.Read(ref _holdReads) == 0)
                    return _inner.ReadAsync(buffer, offset, count, cancellationToken);
                _readEntered.TrySetResult(true);
                return _read.Task;
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                if (Volatile.Read(ref _holdWrites) == 0)
                    return _inner.WriteAsync(buffer, offset, count, cancellationToken);
                _writeEntered.TrySetResult(true);
                return _write.Task;
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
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

            private static TaskCompletionSource<T> NewSource<T>() =>
                new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}
