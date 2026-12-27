using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.SecureProtocol.Org.BouncyCastle.Tls;
using TurboHTTP.Transport.Internal;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Transport.BouncyCastle
{
    /// <summary>
    /// Full-duplex TLS stream over a non-blocking BouncyCastle <see cref="TlsClientProtocol"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// BouncyCastle's own <c>TlsStream</c> compiles no async overrides under Unity's scripting
    /// defines, so every async call falls back to the BCL <see cref="Stream"/> APM path, which
    /// serialises reads and writes on one semaphore: a pending read blocks every write (#36) and
    /// parks a pool thread inside a blocking read. This stream drives the protocol engine in
    /// non-blocking mode instead and performs all socket I/O itself through the inner stream's
    /// async API, so the handshake and every read/write run without blocking a thread (#169).
    /// </para>
    /// <para>
    /// Ownership and concurrency:
    /// <list type="bullet">
    /// <item><c>_protocolLock</c> guards every call into <see cref="TlsClientProtocol"/>. Each call
    /// is CPU-only in non-blocking mode (record encryption/decryption, buffer moves); no I/O and no
    /// <c>await</c> happens while it is held. The one exception is the platform certificate verifier,
    /// which the engine calls synchronously: during the handshake that input runs on a verifier thread
    /// (<see cref="PlatformVerifierThread"/>, #923), which is then the only thread that may touch the
    /// engine and the read buffer.</item>
    /// <item><c>_writeGate</c> serialises ciphertext output on the inner stream so TLS records
    /// leave in the order the engine produced them. Whoever holds it drains the engine's output
    /// queue, including records produced by the read path (alerts, key updates); see
    /// <see cref="FlushPendingOutputAsync"/>.</item>
    /// <item>The read path has a single owner at a time (<c>_readInProgress</c>); it never waits
    /// for <c>_writeGate</c> or for a write, so a stalled write can never block a read (#913): it
    /// starts the flush of the records it produced and, when that flush does not finish inline,
    /// leaves it running as the gate holder (<c>_replyFlush</c>) and returns.</item>
    /// <item>Disposal never blocks on the inner stream (#910): close_notify is written
    /// asynchronously by a task that holds <c>_writeGate</c> (a pending reader flush drains it
    /// too and takes that task's place); when it does not finish inline it owns the inner stream
    /// and disposes it (exactly once, <c>_innerDisposed</c>) when the write ends or at
    /// <see cref="CloseNotifyDrainTimeout"/>.</item>
    /// <item>A read pending when the stream is disposed locally fails with
    /// <see cref="ObjectDisposedException"/> (#915): only the peer's close_notify ends the stream
    /// with 0 (RFC 8446 section 6.1).</item>
    /// <item>The two ciphertext buffers are pooled (#909). Each is rented, used and returned only by the
    /// owner of its path (<c>_readInProgress</c>, <c>_writeGate</c>), so an array an I/O still uses is never
    /// returned: whoever holds or takes that ownership once the inner stream is disposed returns the array. An
    /// I/O that never ends (#344) forfeits it to the GC at <see cref="BufferReleaseBound"/>.</item>
    /// </list>
    /// </para>
    /// </remarks>
    internal sealed class BouncyCastleTlsStream : Stream, ITlsBufferedInput
    {
        // One TLS record of plaintext (RFC 8446 section 5.1: 2^14 bytes).
        private const int PlaintextChunkSize = 16 * 1024;

        // A write that ends at most this far past a full record is encrypted with that record, so both
        // records leave in one inner write (#908): an HTTP/2 DATA frame of the default maximum size is one
        // record of 2^14 bytes and one of 9. Both fit CiphertextBufferSize; the records are the same.
        private const int MaxCoalescedTailSize = 1024;

        // Ciphertext staging for inner reads/writes. Any size works (the engine buffers partial
        // records); one maximum record (2^14 + 2048 + header) keeps a full record per I/O call.
        private const int CiphertextBufferSize = 16 * 1024 + 2048 + 5;

        // Bound on records the read path leaves queued in the engine while a writer holds the
        // gate (CLAUDE.md section 3: peer-controlled sizes are bounded). A legitimate peer makes
        // the client queue at most a few small records (alerts, close_notify); a hostile one can
        // make it queue one alert per tiny record it sends (TLS 1.2 hello_request is answered
        // with a no_renegotiation warning, about 7x amplification) while the socket is stalled.
        internal const int DefaultMaxPendingOutputBytes = 64 * 1024;

        // How long a disposed stream keeps the inner stream open for its close_notify write to
        // finish (#910). The write is a few dozen bytes, so only a peer that stopped reading with
        // a full socket buffer ever reaches the bound; then the socket is closed without it.
        internal static readonly TimeSpan CloseNotifyDrainTimeout = TimeSpan.FromSeconds(2);

        private readonly Stream _inner;
        private readonly InputTrackingClientProtocol _protocol;
        private readonly object _protocolLock = new object();
        private readonly SemaphoreSlim _writeGate = new SemaphoreSlim(1, 1);

        // Owned by the current reader (_readInProgress == 1); rented by its first inner read. Holds
        // plaintext too: the engine decrypts a record that arrives alone in place. Taken out of the field
        // only by Interlocked.Exchange, so it is returned or abandoned exactly once.
        private byte[] _readBuffer;

        // Owned by the _writeGate holder; rented by the first inner write. Ciphertext only. Taken out of
        // the field like _readBuffer.
        private byte[] _writeBuffer;

        // The task of the last read that completed synchronously, reused while the count repeats (#911).
        private Task<int> _lastCompletedRead;

        private int _readInProgress;
        private int _disposed;

        // The flush the read path started last when it did not finish inline (#913). It holds
        // _writeGate while it writes; Dispose hands the inner stream to it like to its own
        // close_notify write. Written by the reader only, read by Dispose.
        private Task _replyFlush;

        // The inner stream is disposed exactly once (DisposeInner), possibly after Dispose has
        // returned, by the close_notify hand-off that owns it then (#910).
        private int _innerDisposed;

        // Set once an inner write failed. Ciphertext the engine handed out is lost then, so the
        // record stream is broken: every later drain fails instead of sending records after a gap
        // (#912: the write path reports the dead socket even when a read swallowed the failure).
        private int _outputFailed;

        /// <summary>
        /// Output bytes the engine may hold after the read path tried to flush; above it the read
        /// fails and the connection is aborted. Settable for tests; set before the first read.
        /// Preserved because the tests set it by reflection (their assembly does not reference this
        /// one) and High stripping removes the otherwise unused setter (#321).
        /// </summary>
        [UnityEngine.Scripting.Preserve]
        internal int MaxPendingOutputBytes { get; [UnityEngine.Scripting.Preserve] set; } = DefaultMaxPendingOutputBytes;

        /// <summary>
        /// How long after the inner stream was disposed an unfinished read or write may keep its pooled
        /// buffer before the array is left to the GC (#909); the I/O then still owns it and nothing is
        /// returned. Settable for tests, like <see cref="MaxPendingOutputBytes"/>.
        /// </summary>
        [UnityEngine.Scripting.Preserve]
        internal TimeSpan BufferReleaseBound { get; [UnityEngine.Scripting.Preserve] set; } = TimeSpan.FromSeconds(2);

        /// <summary>
        /// Bounds for the platform certificate verifier (#923). Settable for tests, like
        /// <see cref="MaxPendingOutputBytes"/>; set before the handshake.
        /// </summary>
        [UnityEngine.Scripting.Preserve]
        internal PlatformVerifierLimits VerifierLimits { get; [UnityEngine.Scripting.Preserve] set; } = PlatformVerifierLimits.Default;

        internal BouncyCastleTlsStream(Stream inner)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _protocol = new InputTrackingClientProtocol();
        }

        public override bool CanRead => Volatile.Read(ref _disposed) == 0;
        public override bool CanWrite => Volatile.Read(ref _disposed) == 0;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        /// <summary>
        /// Runs the client handshake with async I/O on the inner stream. On failure the inner
        /// stream is disposed (after a best-effort send of a locally raised fatal alert) and the
        /// BouncyCastle exception propagates unchanged for the provider to classify.
        /// </summary>
        /// <remarks>
        /// <para>Takes no token: the provider cancels by disposing the inner stream, so a cancel never
        /// leaves a half-written record (#936).</para>
        /// <para>Input that may reach the platform certificate verifier is processed on a verifier
        /// thread, so no pool thread is blocked while it runs or while it waits for a slot (#923). A
        /// verifier that outlives its bound fails the handshake with bad_certificate, but no alert can be
        /// sent: the stuck thread still holds the engine. The connection is closed.</para>
        /// </remarks>
        internal async Task HandshakeAsync(TlsClient client)
        {
            EnterRead();
            bool verifierPending = TurboTlsAuthentication.UsesPlatformVerifier;
            // Set when a verifier thread that never returned kept the engine and the read path.
            bool inputAbandoned = false;
            try
            {
                lock (_protocolLock)
                {
                    _protocol.Connect(client); // queues the ClientHello; never blocks in this mode
                }

                await FlushPendingOutputAsync().ConfigureAwait(false);

                while (true)
                {
                    lock (_protocolLock)
                    {
                        if (!_protocol.IsHandshaking)
                        {
                            if (!_protocol.IsConnected)
                                throw new IOException("The TLS handshake did not complete.");
                            break;
                        }
                    }

                    byte[] ciphertext = RentReadBuffer();
                    int read = await _inner.ReadAsync(
                        new Memory<byte>(ciphertext, 0, CiphertextBufferSize), CancellationToken.None).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        // A transport close, not a TLS verdict: stays a (retryable) network error.
                        throw new IOException("The server closed the connection during the TLS handshake.");
                    }

                    if (verifierPending && CompletesRecord(ciphertext, read))
                    {
                        var outcome = await PlatformVerifierThread.RunAsync(
                            new HandshakeInput(this, ciphertext, read), VerifierLimits).ConfigureAwait(false);
                        if (outcome == PlatformVerifierStepOutcome.Abandoned)
                        {
                            inputAbandoned = true;
                            throw new TlsFatalAlert(AlertDescription.bad_certificate,
                                "Server certificate chain is invalid: " + PlatformVerifierRunner.TimedOutDetail);
                        }

                        verifierPending = outcome != PlatformVerifierStepOutcome.Reached;
                    }
                    else
                    {
                        lock (_protocolLock)
                        {
                            _protocol.OfferInput(ciphertext, 0, read);
                        }
                    }

                    await FlushPendingOutputAsync().ConfigureAwait(false);
                }
            }
            catch
            {
                // One clause: under IL2CPP a later clause catches what a filtered one throws (#320).
                // With inputAbandoned the verifier thread holds _protocolLock and the read path
                // (HandshakeInput gives the latter back): nothing here may wait for either.
                if (!inputAbandoned)
                {
                    // RFC 8446 section 6.2: a locally detected fatal error is reported with an alert.
                    // The engine queued it in its output buffer; deliver it if the socket still works.
                    try
                    {
                        await FlushPendingOutputAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        // Best effort only: the original failure is what the caller needs.
                    }

                    ExitRead();
                }

                Abort();
                throw;
            }

            ExitRead();
        }

        /// <summary>
        /// True when the engine would process at least one record with this input. Input that only adds to
        /// a partial record cannot reach the verifier, so it needs no verifier thread.
        /// </summary>
        private bool CompletesRecord(byte[] ciphertext, int count)
        {
            lock (_protocolLock)
            {
                return _protocol.CompletesRecord(ciphertext, count);
            }
        }

        /// <summary>Handshake ciphertext offered to the engine on a verifier thread (#923).</summary>
        private sealed class HandshakeInput : IPlatformVerifierStep
        {
            private readonly BouncyCastleTlsStream _stream;
            private readonly byte[] _ciphertext;
            private readonly int _count;

            internal HandshakeInput(BouncyCastleTlsStream stream, byte[] ciphertext, int count)
            {
                _stream = stream;
                _ciphertext = ciphertext;
                _count = count;
            }

            public void Execute()
            {
                // Canceled while it waited for a slot: do not start a verification nobody waits for.
                _stream.ThrowIfDisposed();
                lock (_stream._protocolLock)
                {
                    _stream._protocol.OfferInput(_ciphertext, 0, _count);
                }
            }

            // The engine reads the pooled buffer in place, so the read path stayed with this thread.
            public void OnAbandonedStepEnded() => _stream.ExitRead();
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            CheckBufferArguments(buffer, offset, count);
            ValueTask<int> read = ReadAsync(new Memory<byte>(buffer, offset, count), cancellationToken);
            return read.IsCompletedSuccessfully ? CompletedRead(read.Result) : read.AsTask();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            return TryReadDecrypted(buffer, out int read)
                ? new ValueTask<int>(read)
                : ReadCoreAsync(buffer, cancellationToken);
        }

        /// <summary>
        /// Returns bytes the engine already decrypted without an async state machine (#911). Every other
        /// outcome (no data, end of stream, an error, another read in progress) is false:
        /// <see cref="ReadCoreAsync"/> reports it through the returned task.
        /// </summary>
        private bool TryReadDecrypted(Memory<byte> destination, out int read)
        {
            read = 0;
            if (destination.IsEmpty ||
                Volatile.Read(ref _disposed) != 0 ||
                Interlocked.Exchange(ref _readInProgress, 1) != 0)
            {
                return false;
            }

            try
            {
                lock (_protocolLock)
                {
                    return TryTakePlaintext(destination, out read);
                }
            }
            finally
            {
                ExitRead();
            }
        }

        private Task<int> CompletedRead(int count)
        {
            var last = Volatile.Read(ref _lastCompletedRead);
#pragma warning disable RS0030 // A cached task is always completed: Result never blocks.
            if (last != null && last.Result == count)
                return last;
#pragma warning restore RS0030

            last = Task.FromResult(count);
            Volatile.Write(ref _lastCompletedRead, last);
            return last;
        }

        // The synchronous Read and Write need an inner stream that has them. SocketChannelStream (SAEA and poll/select
        // modes) has not: they throw its NotSupportedException, and the connection cannot send after such a Write.
        public override int Read(byte[] buffer, int offset, int count)
        {
            CheckBufferArguments(buffer, offset, count);
            ThrowIfDisposed();
            if (count == 0)
                return 0;

            EnterRead();
            try
            {
                var destination = new Memory<byte>(buffer, offset, count);
                while (true)
                {
                    if (TryReadPlaintext(destination, out int plaintext))
                        return plaintext;

                    byte[] ciphertext = RentReadBuffer();
                    int read = _inner.Read(ciphertext, 0, CiphertextBufferSize);
                    // #915: disposal ends the inner read (often with 0); that is not the peer's end.
                    ThrowIfDisposed();
                    try
                    {
                        ProcessCiphertext(ciphertext, read);
                    }
                    catch
                    {
                        try { FlushPendingOutput(); } catch { }
                        throw;
                    }

                    try
                    {
                        FlushPendingOutput();
                    }
                    catch (Exception) when (HasDeliverableInput())
                    {
                        // See ReadCoreAsync: plaintext or a clean close is delivered first.
                    }

                    EnforceOutputBacklogLimit();
                }
            }
            finally
            {
                ExitRead();
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            CheckBufferArguments(buffer, offset, count);
            return WriteCoreAsync(new ReadOnlyMemory<byte>(buffer, offset, count), cancellationToken).AsTask();
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            return WriteCoreAsync(buffer, cancellationToken);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            CheckBufferArguments(buffer, offset, count);
            ThrowIfDisposed();
            if (count == 0)
                return;

            _writeGate.Wait();
            try
            {
                var source = new ReadOnlyMemory<byte>(buffer, offset, count);
                for (int done = 0; done < source.Length;)
                {
                    done += EncryptChunk(source, done);
                    DrainOutputHoldingGate();
                }
            }
            finally
            {
                ExitWrite();
            }

            FlushPendingOutput();
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            // Every write drains its ciphertext before returning; only the inner stream may buffer.
            ThrowIfDisposed();
            return _inner.FlushAsync(cancellationToken);
        }

        public override void Flush()
        {
            ThrowIfDisposed();
            _inner.Flush();
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                // #910: never block on the inner write (and SocketChannelStream has no
                // synchronous Write). The close_notify write is started asynchronously;
                // it usually completes inline. Otherwise the hand-off owns the inner stream and
                // disposes it when the write ends or at CloseNotifyDrainTimeout, whichever is first.
                Task drain = StartCloseNotify();
                if (drain == null || drain.IsCompleted)
                {
                    if (drain != null)
                        AbandonableTask.Observe(drain);
                    DisposeInner();
                }
                else
                {
                    HandOffCloseNotify(drain);
                }
            }

            base.Dispose(disposing);
        }

        /// <summary>
        /// Sends close_notify (RFC 8446 section 6.1) and awaits its write for at most
        /// <see cref="CloseNotifyDrainTimeout"/>, then disposes the inner stream.
        /// </summary>
        public override async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Task drain = StartCloseNotify();
                if (drain != null)
                {
                    if (!drain.IsCompleted)
                    {
                        using var bound = new CancellationTokenSource();
                        Task delay = Task.Delay(CloseNotifyDrainTimeout, bound.Token);
                        await Task.WhenAny(drain, delay).ConfigureAwait(false);
                        bound.Cancel();
                    }

                    // A drain still pending here fails once the inner stream is disposed below.
                    AbandonableTask.Observe(drain);
                }

                DisposeInner();
            }

            Dispose();
        }

        /// <summary>
        /// Queues close_notify and starts writing it when no write owns the record stream;
        /// otherwise (or when the engine refuses) returns null and the socket is closed as is.
        /// The returned task holds <c>_writeGate</c> until the write ends. When the gate is held
        /// by a flush the read path started (#913), that flush is returned instead: it re-checks
        /// the queue after its write and drains close_notify too. Any other gate holder closes
        /// the socket as is.
        /// </summary>
        private Task StartCloseNotify()
        {
            try
            {
                lock (_protocolLock)
                {
                    _protocol.Close();
                }

            }
            catch
            {
                // Best effort: the engine may already have failed.
                return null;
            }

            // The gate comes first, the queue check second: a reply flush holds the gate while its
            // records are in flight even when the queue is already empty (the peer's close_notify
            // was answered and Close() queued nothing), and that write is handed off, not cut off.
            if (!_writeGate.Wait(0))
            {
                // A reply flush holding the gate re-checks the queue after its write, so it
                // also drains close_notify (#913). One that already released the gate is never
                // relied on: the free gate was taken here instead.
                Task replyFlush = Volatile.Read(ref _replyFlush);
                return replyFlush != null && !replyFlush.IsCompleted ? replyFlush : null;
            }

            bool pending;
            try
            {
                pending = HasPendingOutput();
            }
            catch
            {
                pending = false;
            }

            if (!pending)
            {
                ExitWrite();
                return null;
            }

            return DrainCloseNotifyHoldingGateAsync();
        }

        private async Task DrainCloseNotifyHoldingGateAsync()
        {
            try
            {
                await DrainOutputHoldingGateAsync().ConfigureAwait(false);
            }
            finally
            {
                ExitWrite();
            }
        }

        /// <summary>
        /// Gives the pending close_notify write ownership of the inner stream: it is disposed when
        /// the write ends in any state, or when the bound fires (which also fails a stalled write).
        /// </summary>
        private void HandOffCloseNotify(Task drain)
        {
            AbandonableTask.Observe(drain);
            _ = Task.WhenAny(drain, Task.Delay(CloseNotifyDrainTimeout)).ContinueWith(
                static (_, state) => ((BouncyCastleTlsStream)state).DisposeInner(),
                this,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        /// <summary>
        /// Closes the transport without a close_notify (failed or abandoned handshake). Safe while the
        /// handshake still runs: its pending I/O fails or, when it never ends, forfeits its buffer.
        /// </summary>
        internal void Abort()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            DisposeInner();
        }

        private void DisposeInner()
        {
            if (Interlocked.Exchange(ref _innerDisposed, 1) != 0)
                return;

            try { _inner.Dispose(); } catch { }

            ReturnReadBufferIfIdle();
            ReturnWriteBufferIfIdle();
            if (Volatile.Read(ref _readBuffer) != null || Volatile.Read(ref _writeBuffer) != null)
            {
                // An I/O is still in flight: it returns its buffer when it ends, until the bound.
                _ = Task.Delay(BufferReleaseBound).ContinueWith(
                    static (_, state) => ((BouncyCastleTlsStream)state).AbandonBuffers(),
                    this,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }

        // Caller owns the read path.
        private byte[] RentReadBuffer() => _readBuffer ??= TransportBufferPool.Rent(CiphertextBufferSize);

        /// <summary>
        /// Returns the read buffer unless a read owns it; that read then returns it in
        /// <see cref="ExitRead"/>. Called only once the inner stream is disposed.
        /// </summary>
        private void ReturnReadBufferIfIdle()
        {
            if (Interlocked.CompareExchange(ref _readInProgress, 1, 0) != 0)
                return;

            TransportBufferPool.Return(Interlocked.Exchange(ref _readBuffer, null), clearArray: true);
            Interlocked.Exchange(ref _readInProgress, 0);
        }

        /// <summary>Same for the write buffer: a gate holder returns it in <see cref="ExitWrite"/>.</summary>
        private void ReturnWriteBufferIfIdle()
        {
            if (!_writeGate.Wait(0))
                return;

            TransportBufferPool.Return(Interlocked.Exchange(ref _writeBuffer, null), clearArray: false);
            _writeGate.Release();
        }

        // The I/O keeps the array it was given, so it must not reach another renter: only the count changes.
        private void AbandonBuffers()
        {
            TransportBufferPool.Abandon(Interlocked.Exchange(ref _readBuffer, null));
            TransportBufferPool.Abandon(Interlocked.Exchange(ref _writeBuffer, null));
        }

        // Full fence: DisposeInner sets the flag and then looks for an idle owner; an owner that leaves
        // ends its ownership and then reads the flag. One of the two always sees the other.
        private bool IsInnerDisposed() => Interlocked.CompareExchange(ref _innerDisposed, 0, 0) != 0;

        private async ValueTask<int> ReadCoreAsync(Memory<byte> destination, CancellationToken ct)
        {
            ThrowIfDisposed();
            if (destination.Length == 0)
                return 0;

            EnterRead();
            try
            {
                while (true)
                {
                    if (TryReadPlaintext(destination, out int plaintext))
                        return plaintext;

                    byte[] ciphertext = RentReadBuffer();
                    int read = await _inner.ReadAsync(new Memory<byte>(ciphertext, 0, CiphertextBufferSize), ct)
                        .ConfigureAwait(false);
                    // #915: disposal ends the inner read (often with 0); that is not the peer's end.
                    ThrowIfDisposed();
                    try
                    {
                        ProcessCiphertext(ciphertext, read);
                    }
                    catch
                    {
                        // A locally raised fatal alert sits in the output queue (RFC 8446 6.2).
                        try { await FlushPendingOutputAsync().ConfigureAwait(false); } catch { }
                        throw;
                    }

                    // #913: the reply (our close_notify, an alert, a key update) is started, not
                    // awaited: its write is not cancelable (DrainOutputHoldingGateAsync), so
                    // awaiting it would hold back decrypted data and ignore this read's token
                    // while the socket is stalled.
                    ValueTask flush = FlushPendingOutputAsync();
                    if (flush.IsCompleted)
                    {
                        try
                        {
                            await flush.ConfigureAwait(false);
                        }
                        catch (Exception) when (HasDeliverableInput())
                        {
                            // #912: the records just processed left decrypted bytes or the peer's
                            // close_notify (RFC 8446 section 6.1: a clean end of data), and the reply
                            // this read sent on their behalf failed. That reply is best effort: the
                            // loop delivers the data or end of stream, and the next write reports
                            // the dead socket (_outputFailed). With nothing to deliver the failure
                            // propagates as before.
                        }
                    }
                    else
                    {
                        // The flush holds _writeGate until its write ends, like a writer: later
                        // records queue behind it under the backlog bound below, a failure sets
                        // _outputFailed for the next write, and Dispose hands it the inner stream.
                        Task pending = flush.AsTask();
                        AbandonableTask.Observe(pending);
                        Volatile.Write(ref _replyFlush, pending);
                    }

                    EnforceOutputBacklogLimit();
                }
            }
            finally
            {
                ExitRead();
            }
        }

        private async ValueTask WriteCoreAsync(ReadOnlyMemory<byte> source, CancellationToken ct)
        {
            ThrowIfDisposed();
            if (source.IsEmpty)
                return;

            await _writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                for (int done = 0; done < source.Length;)
                {
                    done += EncryptChunk(source, done);
                    await DrainOutputHoldingGateAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                ExitWrite();
            }

            // Records a concurrent reader queued while this write held the gate.
            await FlushPendingOutputAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// Encrypts up to one record of plaintext, or one and a short tail record, into the engine's output
        /// queue. The engine splits at 2^14 bytes.
        /// </summary>
        /// <remarks>Caller holds <c>_writeGate</c>.</remarks>
        private int EncryptChunk(ReadOnlyMemory<byte> source, int offset)
        {
            int count = source.Length - offset;
            if (count > PlaintextChunkSize + MaxCoalescedTailSize)
                count = PlaintextChunkSize;

            var chunk = source.Slice(offset, count);
            if (MemoryMarshal.TryGetArray(chunk, out ArraySegment<byte> segment))
            {
                lock (_protocolLock)
                {
                    _protocol.WriteApplicationData(segment.Array, segment.Offset, count);
                }

                return count;
            }

            byte[] scratch = TransportBufferPool.Rent(count);
            try
            {
                chunk.CopyTo(scratch);
                lock (_protocolLock)
                {
                    _protocol.WriteApplicationData(scratch, 0, count);
                }
            }
            finally
            {
                TransportBufferPool.Return(scratch, clearArray: true); // plaintext
            }

            return count;
        }

        /// <summary>
        /// Returns decrypted bytes if any are queued, or end of stream (0) once the peer's
        /// close_notify was processed. Caller owns the read path.
        /// </summary>
        private bool TryReadPlaintext(Memory<byte> destination, out int read)
        {
            lock (_protocolLock)
            {
                if (TryTakePlaintext(destination, out read))
                    return true;

                if (_protocol.IsClosed)
                {
                    if (_protocol.IsFailed)
                        throw new IOException("The TLS connection has failed.");

                    // #915: Dispose closes the engine (StartCloseNotify) after setting _disposed;
                    // a closed engine on a live stream can only be the peer's close_notify.
                    ThrowIfDisposed();
                    read = 0;
                    return true;
                }
            }

            read = 0;
            return false;
        }

        /// <summary>Moves decrypted bytes out of the engine. Caller owns the read path and holds <c>_protocolLock</c>.</summary>
        private bool TryTakePlaintext(Memory<byte> destination, out int read)
        {
            read = 0;
            if (_protocol.GetAvailableInputBytes() <= 0)
                return false;

            if (MemoryMarshal.TryGetArray((ReadOnlyMemory<byte>)destination, out ArraySegment<byte> segment))
            {
                read = _protocol.ReadInput(segment.Array, segment.Offset, destination.Length);
                return true;
            }

            int count = Math.Min(destination.Length, PlaintextChunkSize);
            byte[] scratch = TransportBufferPool.Rent(count);
            try
            {
                read = _protocol.ReadInput(scratch, 0, count);
                scratch.AsSpan(0, read).CopyTo(destination.Span);
            }
            finally
            {
                TransportBufferPool.Return(scratch, clearArray: true); // plaintext
            }

            return true;
        }

        /// <summary>Feeds ciphertext (or end of stream) read from the inner stream to the engine.</summary>
        private void ProcessCiphertext(byte[] ciphertext, int read)
        {
            lock (_protocolLock)
            {
                if (read <= 0)
                {
                    // Same contract as the blocking engine: end of stream without close_notify
                    // throws TlsNoCloseNotifyException (an IOException).
                    _protocol.CloseInput();
                }
                else
                {
                    _protocol.OfferInput(ciphertext, 0, read);
                }
            }
        }

        /// <summary>
        /// True when the next <see cref="TryReadPlaintext"/> has something to return without an
        /// error: decrypted bytes, or end of stream after the peer's close_notify.
        /// </summary>
        private bool HasDeliverableInput()
        {
            lock (_protocolLock)
            {
                return _protocol.GetAvailableInputBytes() > 0 || (_protocol.IsClosed && !_protocol.IsFailed);
            }
        }

        /// <summary>
        /// Peer input the engine holds that no read has returned yet (#1173): decrypted application
        /// data, or the ciphertext of a record not complete yet (non-blocking mode processes every
        /// complete record on OfferInput, so whatever stays queued is a partial one). The pool checks
        /// it before reusing an HTTP/1.1 connection: bytes past a complete response would be parsed
        /// as the next response. A disposed stream reports false (it is never pooled).
        /// </summary>
        bool ITlsBufferedInput.HasBufferedInput
        {
            get
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return false;

                lock (_protocolLock)
                {
                    return _protocol.GetAvailableInputBytes() > 0 || _protocol.QueuedRecordBytes > 0;
                }
            }
        }

        /// <summary>
        /// The non-blocking client engine, exposing the size of its ciphertext input queue
        /// (<c>m_inputBuffers</c>, protected in the vendored engine, which is never edited).
        /// Called only under <c>_protocolLock</c>.
        /// </summary>
        private sealed class InputTrackingClientProtocol : TlsClientProtocol
        {
            internal int QueuedRecordBytes => m_inputBuffers.Available;

            /// <summary>True when the queue plus <paramref name="input"/> holds a whole record.</summary>
            internal bool CompletesRecord(byte[] input, int count)
            {
                int queued = m_inputBuffers.Available;
                if (queued + count < RecordFormat.FragmentOffset)
                    return false;

                var header = new byte[RecordFormat.FragmentOffset];
                int fromQueue = m_inputBuffers.Peek(header);
                Buffer.BlockCopy(input, 0, header, fromQueue, header.Length - fromQueue);
                int length = (header[RecordFormat.LengthOffset] << 8) | header[RecordFormat.LengthOffset + 1];
                return queued + count >= RecordFormat.FragmentOffset + length;
            }
        }

        private bool HasPendingOutput()
        {
            lock (_protocolLock)
            {
                return _protocol.GetAvailableOutputBytes() > 0;
            }
        }

        /// <summary>
        /// Called by the reader after its flush attempt. When a writer holds the gate (stalled on
        /// a full socket) the flush cannot run, and every record the peer makes the engine queue
        /// stays in memory; past the bound the connection is aborted instead of growing the queue.
        /// Disposing the inner stream also fails the stalled write.
        /// </summary>
        private void EnforceOutputBacklogLimit()
        {
            int pending;
            lock (_protocolLock)
            {
                pending = _protocol.GetAvailableOutputBytes();
            }

            if (pending <= MaxPendingOutputBytes)
                return;

            Abort();
            throw new IOException(
                "The TLS peer caused more queued output than the connection can send; connection aborted.");
        }

        // Caller holds _writeGate.
        private int TakeOutput(out byte[] ciphertext)
        {
            lock (_protocolLock)
            {
                if (_protocol.GetAvailableOutputBytes() <= 0)
                {
                    ciphertext = null;
                    return 0;
                }

                ciphertext = _writeBuffer ??= TransportBufferPool.Rent(CiphertextBufferSize);
                return _protocol.ReadOutput(ciphertext, 0, CiphertextBufferSize);
            }
        }

        /// <remarks>
        /// Not cancelable: ciphertext taken from the engine must reach the socket, or the record
        /// stream is desynchronised for every later write. A stalled socket is broken by disposal.
        /// </remarks>
        private async ValueTask DrainOutputHoldingGateAsync()
        {
            ThrowIfOutputFailed();
            try
            {
                int count;
                while ((count = TakeOutput(out byte[] ciphertext)) > 0)
                {
                    await _inner.WriteAsync(new ReadOnlyMemory<byte>(ciphertext, 0, count), CancellationToken.None)
                        .ConfigureAwait(false);
                }
            }
            catch
            {
                Volatile.Write(ref _outputFailed, 1);
                throw;
            }
        }

        private void DrainOutputHoldingGate()
        {
            ThrowIfOutputFailed();
            try
            {
                int count;
                while ((count = TakeOutput(out byte[] ciphertext)) > 0)
                {
                    _inner.Write(ciphertext, 0, count);
                }
            }
            catch
            {
                Volatile.Write(ref _outputFailed, 1);
                throw;
            }
        }

        private void ThrowIfOutputFailed()
        {
            if (Volatile.Read(ref _outputFailed) != 0)
                throw new IOException("An earlier write on the TLS connection failed; it can no longer send.");
        }

        /// <summary>
        /// Sends queued records when no writer holds the gate. A writer that holds it drains the
        /// queue before releasing and calls this again afterwards, and every producer checks the
        /// queue after enqueuing, so no record is stranded and no caller ever waits for the gate.
        /// </summary>
        private async ValueTask FlushPendingOutputAsync()
        {
            while (HasPendingOutput() && _writeGate.Wait(0))
            {
                try
                {
                    await DrainOutputHoldingGateAsync().ConfigureAwait(false);
                }
                finally
                {
                    ExitWrite();
                }
            }
        }

        private void FlushPendingOutput()
        {
            while (HasPendingOutput() && _writeGate.Wait(0))
            {
                try
                {
                    DrainOutputHoldingGate();
                }
                finally
                {
                    ExitWrite();
                }
            }
        }

        private void EnterRead()
        {
            if (Interlocked.Exchange(ref _readInProgress, 1) != 0)
            {
                // Disposal takes the read path for a moment to return the buffer.
                ThrowIfDisposed();
                throw new InvalidOperationException("Concurrent reads on a TLS stream are not supported.");
            }
        }

        private void ExitRead()
        {
            Interlocked.Exchange(ref _readInProgress, 0);
            if (IsInnerDisposed())
                ReturnReadBufferIfIdle();
        }

        private void ExitWrite()
        {
            _writeGate.Release();
            if (IsInnerDisposed())
                ReturnWriteBufferIfIdle();
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(BouncyCastleTlsStream));
        }

        private static void CheckBufferArguments(byte[] buffer, int offset, int count)
        {
            if (buffer == null)
                throw new ArgumentNullException(nameof(buffer));
            if (offset < 0 || offset > buffer.Length)
                throw new ArgumentOutOfRangeException(nameof(offset));
            if (count < 0 || count > buffer.Length - offset)
                throw new ArgumentOutOfRangeException(nameof(count));
        }
    }
}
