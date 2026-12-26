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
    /// The oracle is the stream's own buffer fields: a field is the only way to its array, so an array whose field
    /// is null cannot be given back again. The process-wide counters then tell a missing return from a return and an
    /// abandoned array from a returned one. They are compared as bounds only, because work of an earlier test may
    /// still give arrays back during this one. The test assembly does not reference the BouncyCastle assembly, hence
    /// the reflection.
    /// </summary>
    [TestFixture]
    public class BouncyCastleBufferPoolTests
    {
        private const int SettleMs = 20000;
        private const string ReadBuffer = "_readBuffer";
        private const string WriteBuffer = "_writeBuffer";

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
                var (secure, _) = await ConnectHeldAsync(provider, port, Timeout.InfiniteTimeSpan);
                var received = new byte[Payload.Length];
                await BouncyCastleLoopbackServer.ReadExactAsync(secure, received, received.Length);
                CollectionAssert.AreEqual(Payload, received);
                byte[] readBuffer = BufferOf(secure, ReadBuffer);
                Assert.IsNotNull(readBuffer, "The read buffer is rented.");
                Assert.IsNotNull(BufferOf(secure, WriteBuffer), "The write buffer is rented.");
                long clearedBefore = ByteArrayPool.GetDiagnostics().ClearOnReturnCount;

                if (async)
                    await secure.DisposeAsync();
                else
                    secure.Dispose();
                await UntilReturned(secure, "Both buffers must be returned.");

                // The engine decrypts a record that arrives alone in place, so the read buffer held the payload.
                // Not compared with zeros: the server in this process may already rent the returned array.
                Assert.GreaterOrEqual(ByteArrayPool.GetDiagnostics().ClearOnReturnCount - clearedBefore, 1,
                    "The read buffer is cleared on return.");
                Assert.AreEqual(-1, readBuffer.AsSpan().IndexOf(Payload), "The payload must not stay in the array.");

                secure.Dispose();
                await secure.DisposeAsync();
                await UntilReturned(secure, "A second disposal must leave no buffer behind.");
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
                await UntilReturned(null, "A failed handshake must return its buffers.");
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
                await Until(() => BufferOf(secure, WriteBuffer) == null && Outstanding <= 1,
                    "The idle write buffer must be returned while the read is in flight.");
                Assert.IsNotNull(BufferOf(secure, ReadBuffer), "The read still owns its buffer.");

                inner.EndRead();
                await AssertFails(read);
                await UntilReturned(secure, "The read must return its buffer when it ends.");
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
                await Until(() => BufferOf(secure, ReadBuffer) == null && Outstanding <= 1,
                    "The idle read buffer must be returned while the write is in flight.");
                Assert.IsNotNull(BufferOf(secure, WriteBuffer), "The write still owns its buffer.");

                inner.EndWrite();
                await AssertFails(write);
                await UntilReturned(secure, "The write must return its buffer when it ends.");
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
                await UntilOneAbandoned(secure, "Only the buffer of a read that does not end is given up, at the bound.");

                inner.EndRead();
                await AssertFails(read);
                await UntilOneAbandoned(secure, "The read must find no buffer to give back when it ends later.");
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

                    await UntilOneAbandoned(null, "Only the buffer of the pending read is given up, and none is kept.");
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
                    var (secure, _) = await ConnectHeldAsync(provider, port, Timeout.InfiniteTimeSpan);
                    var read = Task.Run(() => secure.ReadAsync(new byte[16], 0, 16, CancellationToken.None));
                    var write = Task.Run(async () =>
                    {
                        while (true)
                            await secure.WriteAsync(new byte[20000], 0, 20000, CancellationToken.None);
                    });
                    await Task.WhenAll(
                        Task.Run(() => secure.Dispose()), AssertFails(read), AssertFails(write));
                    await UntilReturned(secure, "Every buffer must be returned whatever the order of dispose and I/O.");
                }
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
                await Until(() => Outstanding <= 2, "Only the stream's two buffers stay rented.");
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
            System.Threading.Tasks.Parallel.For(0, 8, _ =>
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

        // An upper bound on what this test still holds: an earlier test's array given back meanwhile lowers it.
        private long Outstanding => PoolCounters.Capture().ByteArrays - _begin.ByteArrays;

        /// <summary>Both buffers of <paramref name="secure"/> (null: a stream the test never got) went back to the pool.</summary>
        private Task UntilReturned(Stream secure, string message) =>
            Until(() => HoldsNoBuffer(secure) && Outstanding <= 0
                && PoolCounters.Capture().ArraysAbandonedSince(_begin) == 0, message);

        /// <summary>
        /// The stream holds no buffer and gave exactly one up. Two bounds, because an earlier test's return lowers
        /// <see cref="PoolCounters.ArraysAbandonedSince"/> and its abandon raises the raw count.
        /// </summary>
        private Task UntilOneAbandoned(Stream secure, string message) =>
            Until(() =>
            {
                var now = PoolCounters.Capture();
                return HoldsNoBuffer(secure) && Outstanding <= 0
                    && now.AbandonedByteArrays - _begin.AbandonedByteArrays >= 1
                    && now.ArraysAbandonedSince(_begin) <= 1;
            }, message);

        private static bool HoldsNoBuffer(Stream secure) =>
            secure == null || (BufferOf(secure, ReadBuffer) == null && BufferOf(secure, WriteBuffer) == null);

        private static Task Until(Func<bool> condition, string message) =>
            TestWait.UntilAsync(condition, message, SettleMs);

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

        // An infinite bound keeps the stream from giving a buffer up later, which would hide one it still holds.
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
