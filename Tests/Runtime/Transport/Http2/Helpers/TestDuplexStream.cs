using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Tests.Transport.Http2.Helpers
{
    /// <summary>
    /// A bidirectional in-memory stream pair for testing Http2Connection without real TCP.
    /// Writes on one side are readable on the other; a pending async read holds no thread.
    /// By default a read returns at most one write; with a <see cref="ReadSchedule"/> each read also
    /// stops at the schedule's next size, so a write (a frame header included) arrives in several reads,
    /// as TCP may segment it (RFC 9113 section 4.1, #890).
    /// </summary>
    internal class TestDuplexStream
    {
        private readonly BlockingStream _clientToServer;
        private readonly BlockingStream _serverToClient;

        public Stream ClientStream { get; }
        public Stream ServerStream { get; }

        /// <param name="clientReads">Caps each read of <see cref="ClientStream"/> (what the server wrote); null: uncapped.</param>
        /// <param name="serverReads">Caps each read of <see cref="ServerStream"/> (what the client wrote); null: uncapped.</param>
        public TestDuplexStream(ReadSchedule clientReads = null, ReadSchedule serverReads = null)
        {
            _clientToServer = new BlockingStream(serverReads);
            _serverToClient = new BlockingStream(clientReads);

            ClientStream = new DuplexStreamEndpoint(_serverToClient, _clientToServer);
            ServerStream = new DuplexStreamEndpoint(_clientToServer, _serverToClient);
        }

        /// <summary>Async reads of <see cref="ClientStream"/> waiting for data (e.g. a parked HTTP/2 read loop).</summary>
        public int PendingClientReads => _serverToClient.PendingReads;

        /// <summary>What <see cref="ClientStream"/> reads from. The connection's stream keeps it reachable.</summary>
        internal BlockingStream ClientReads => _serverToClient;

        /// <summary>Async reads of <see cref="ServerStream"/> waiting for data.</summary>
        public int PendingServerReads => _clientToServer.PendingReads;

        /// <summary>Completes once no async read of <see cref="ClientStream"/> is waiting.</summary>
        public Task WhenNoPendingClientReadAsync() => _serverToClient.WhenNoPendingReadAsync();

        /// <summary>
        /// One endpoint: reads from one BlockingStream, writes to another.
        /// </summary>
        private class DuplexStreamEndpoint : Stream
        {
            private readonly BlockingStream _readSource;
            private readonly BlockingStream _writeTarget;
            private volatile bool _disposed;

            public DuplexStreamEndpoint(BlockingStream readSource, BlockingStream writeTarget)
            {
                _readSource = readSource;
                _writeTarget = writeTarget;
            }

            public override bool CanRead => true;
            public override bool CanWrite => true;
            public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                return _readSource.Read(buffer, offset, count);
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count,
                CancellationToken cancellationToken)
            {
                return _readSource.ReadAsync(buffer, offset, count, cancellationToken);
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                _writeTarget.Write(buffer, offset, count);
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count,
                CancellationToken cancellationToken)
            {
                return _writeTarget.WriteAsync(buffer, offset, count, cancellationToken);
            }

            public override void Flush() { }
            public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (!_disposed)
                {
                    _disposed = true;
                    _writeTarget.CompleteWriting();
                }
                base.Dispose(disposing);
            }
        }
    }

    /// <summary>
    /// A thread-safe byte queue that supports async Read/Write.
    /// Write enqueues bytes; Read dequeues them, waiting while empty. A pending <see cref="ReadAsync"/>
    /// awaits a semaphore and holds no thread: the earlier Task.Run around BlockingCollection.TryTake parked
    /// a thread-pool thread per pending read, so every HTTP/2 connection the tests left reading held one,
    /// and on the IL2CPP player (4 minimum workers, slow injection) they starved the pool for minutes (#1297).
    /// </summary>
    internal class BlockingStream
    {
        // The written chunks, then a null end marker after CompleteWriting; _available counts the queued entries.
        private readonly ConcurrentQueue<byte[]> _chunks = new ConcurrentQueue<byte[]>();
        private readonly SemaphoreSlim _available = new SemaphoreSlim(0);
        private readonly object _gate = new object();
        // Single reader, like _currentChunk: only the read path calls it.
        private readonly ReadSchedule _readSchedule;
        private bool _completed;
        private byte[] _currentChunk;
        private int _currentOffset;
        // Interlocked: async reads waiting on _available. _idle (under _gate) completes when it drops to zero.
        private int _pendingReads;
        // For Describe: the latest read that had to wait, and the thread its wait resumed on (0: not yet).
        private volatile Task _lastRead;
        private volatile int _lastReadResumedOn;
        private TaskCompletionSource<bool> _idle;

        public BlockingStream(ReadSchedule readSchedule = null)
        {
            _readSchedule = readSchedule;
        }

        public int PendingReads => Volatile.Read(ref _pendingReads);

        /// <summary>
        /// For the message of a failed leak check (#1719). A read still waiting after the end was written: with 0
        /// entries free the end marker was given to that read, with 1 the token had already taken the read out of
        /// the semaphore's queue. Either way the wait was ended and only its continuation is missing. "Last read" says
        /// whose: with the read completed, its reader was not resumed; with the wait resumed and the read not
        /// completed, the thread that resumed it is still inside.
        /// </summary>
        internal string Describe()
        {
            lock (_gate)
                return $"reads waiting={PendingReads}, entries free={_available.CurrentCount}, end written={_completed}, "
                    + $"last read={_lastRead?.Status.ToString() ?? "none"} (wait resumed on thread {_lastReadResumedOn})";
        }

        public Task WhenNoPendingReadAsync()
        {
            lock (_gate)
            {
                if (Volatile.Read(ref _pendingReads) == 0)
                    return Task.CompletedTask;
                _idle ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                return _idle.Task;
            }
        }

        public void Write(byte[] buffer, int offset, int count)
        {
            if (count <= 0) return;
            var copy = new byte[count];
            Array.Copy(buffer, offset, copy, 0, count);
            lock (_gate)
            {
                // As BlockingCollection.Add after CompleteAdding.
                if (_completed)
                    throw new InvalidOperationException("The stream was completed for writing.");
                _chunks.Enqueue(copy);
            }
            _available.Release();
        }

        public Task WriteAsync(byte[] buffer, int offset, int count,
            CancellationToken cancellationToken)
        {
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            if (_currentChunk != null && _currentOffset < _currentChunk.Length)
                return ConsumeCurrentChunk(buffer, offset, count);

            _available.Wait();
            return TakeChunk(buffer, offset, count);
        }

        public Task<int> ReadAsync(byte[] buffer, int offset, int count,
            CancellationToken cancellationToken)
        {
            if (_currentChunk != null && _currentOffset < _currentChunk.Length)
                return Task.FromResult(ConsumeCurrentChunk(buffer, offset, count));

            _lastReadResumedOn = 0;
            var read = ReadAsyncCore(buffer, offset, count, cancellationToken);
            _lastRead = read;
            return read;
        }

        private async Task<int> ReadAsyncCore(byte[] buffer, int offset, int count,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _pendingReads);
            try
            {
                await _available.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _lastReadResumedOn = Environment.CurrentManagedThreadId;
                if (Interlocked.Decrement(ref _pendingReads) == 0)
                    SignalIdle();
            }

            return TakeChunk(buffer, offset, count);
        }

        private void SignalIdle()
        {
            TaskCompletionSource<bool> idle;
            lock (_gate)
            {
                // A read that started after the decrement keeps the waiters waiting for its own end.
                if (Volatile.Read(ref _pendingReads) != 0 || _idle == null)
                    return;
                idle = _idle;
                _idle = null;
            }
            idle.TrySetResult(true);
        }

        // Called after the semaphore granted one queued entry, so the dequeue always finds it.
        private int TakeChunk(byte[] buffer, int offset, int count)
        {
            _chunks.TryDequeue(out var chunk);
            if (chunk == null)
            {
                // The end marker: put it back so every later read ends too.
                _chunks.Enqueue(null);
                _available.Release();
                _currentChunk = null;
                return 0;
            }

            _currentChunk = chunk;
            _currentOffset = 0;
            return ConsumeCurrentChunk(buffer, offset, count);
        }

        private int ConsumeCurrentChunk(byte[] buffer, int offset, int count)
        {
            int available = _currentChunk.Length - _currentOffset;
            int toCopy = Math.Min(available, count);
            if (_readSchedule != null && toCopy > 0)
                toCopy = Math.Min(toCopy, _readSchedule.Next());
            Array.Copy(_currentChunk, _currentOffset, buffer, offset, toCopy);
            _currentOffset += toCopy;
            return toCopy;
        }

        public void CompleteWriting()
        {
            lock (_gate)
            {
                if (_completed) return;
                _completed = true;
                _chunks.Enqueue(null);
            }
            _available.Release();
        }
    }
}
