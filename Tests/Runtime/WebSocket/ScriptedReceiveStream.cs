using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// The client's end of an <see cref="InMemoryWebSocketPeer"/> whose server bytes come from an array. The first
    /// read (the 101) is the peer's; the next one waits for <see cref="Start"/>; from then on every read completes at
    /// once, so the receive loop handles the whole script on one thread between <see cref="OnFirstRead"/> and
    /// <see cref="OnScriptConsumed"/>, which run on that thread. Reads after the script go to the peer again.
    /// </summary>
    internal sealed class ScriptedReceiveStream : Stream
    {
        private readonly Stream _inner;
        private readonly byte[] _script;
        private readonly int _maxRead;
        private readonly TaskCompletionSource<bool> _started =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _consumed =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _reads;
        private int _position;

        /// <param name="maxRead">Most script bytes one read returns, so frames can be aligned to reads.</param>
        public ScriptedReceiveStream(Stream inner, byte[] script, int maxRead = int.MaxValue)
        {
            _inner = inner;
            _script = script;
            _maxRead = maxRead;
        }

        /// <summary>Runs on the receive loop's thread when it asks for the first script byte.</summary>
        public Action OnFirstRead { get; set; }

        /// <summary>Runs on the receive loop's thread at every later read of the script.</summary>
        public Action OnNextRead { get; set; }

        /// <summary>Runs on the receive loop's thread at the read after the last script byte.</summary>
        public Action OnScriptConsumed { get; set; }

        /// <summary>Completes when the loop has handled the script and reads on; faults when a hook throws.</summary>
        public Task Consumed => _consumed.Task;

        public void Start() => _started.TrySetResult(true);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            int read = _reads++;
            if (read == 0)
                return _inner.ReadAsync(buffer, offset, count, cancellationToken);

            return read == 1
                ? FirstReadAsync(buffer, offset, count, cancellationToken)
                : NextRead(buffer, offset, count, cancellationToken);
        }

        private async Task<int> FirstReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            await _started.Task.ConfigureAwait(false);
            Run(OnFirstRead);
            return await TakeAsync(buffer, offset, count, ct).ConfigureAwait(false);
        }

        private Task<int> NextRead(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            if (_position < _script.Length)
            {
                Run(OnNextRead);
            }
            else if (!_consumed.Task.IsCompleted)
            {
                Run(OnScriptConsumed);
                _consumed.TrySetResult(true);
            }

            return TakeAsync(buffer, offset, count, ct);
        }

        private Task<int> TakeAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            int taken = Math.Min(Math.Min(count, _maxRead), _script.Length - _position);
            if (taken == 0)
                return _inner.ReadAsync(buffer, offset, count, ct);

            Buffer.BlockCopy(_script, _position, buffer, offset, taken);
            _position += taken;
            return Task.FromResult(taken);
        }

        private void Run(Action hook)
        {
            try
            {
                hook?.Invoke();
            }
            catch (Exception ex)
            {
                _consumed.TrySetException(ex);
                throw;
            }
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

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _inner.WriteAsync(buffer, offset, count, cancellationToken);

        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
        public override void Flush() => _inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _inner.Dispose();

            base.Dispose(disposing);
        }

        /// <summary>Appends one unmasked server frame (RFC 6455 section 5.2) with a payload of up to 65535 bytes.</summary>
        public static void AppendFrame(MemoryStream wire, byte firstByte, byte[] payload, int offset, int length)
        {
            wire.WriteByte(firstByte);
            if (length <= 125)
            {
                wire.WriteByte((byte)length);
            }
            else
            {
                wire.WriteByte(126);
                wire.WriteByte((byte)(length >> 8));
                wire.WriteByte((byte)length);
            }

            wire.Write(payload, offset, length);
        }

        /// <summary>A binary message of <paramref name="payload"/> in fragments of <paramref name="fragmentSize"/>.</summary>
        public static byte[] FragmentedMessage(byte[] payload, int fragmentSize)
        {
            using var wire = new MemoryStream();
            for (int offset = 0; offset < payload.Length; offset += fragmentSize)
            {
                int length = Math.Min(fragmentSize, payload.Length - offset);
                int fin = offset + length == payload.Length ? 0x80 : 0;
                AppendFrame(wire, (byte)(fin | (offset == 0 ? 0x02 : 0x00)), payload, offset, length);
            }

            return wire.ToArray();
        }
    }
}
