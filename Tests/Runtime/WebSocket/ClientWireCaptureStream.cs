using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// The client's end of an <see cref="InMemoryWebSocketPeer"/> that keeps a copy of every byte written after the
    /// opening handshake request, i.e. the frames as they went out, headers and mask keys included.
    /// </summary>
    internal sealed class ClientWireCaptureStream : DelegatingClientStream
    {
        internal const string DeflateHeader =
            "permessage-deflate; server_no_context_takeover; client_no_context_takeover";

        private readonly object _gate = new object();
        private readonly MemoryStream _written = new MemoryStream();
        private bool _requestDone;
        private TaskCompletionSource<bool> _held;
        private TaskCompletionSource<bool> _release;

        public ClientWireCaptureStream(Stream inner)
            : base(inner)
        {
        }

        /// <summary>Number of frame bytes written so far.</summary>
        public long FrameBytes
        {
            get
            {
                lock (_gate)
                    return _written.Length;
            }
        }

        /// <summary>The frame bytes written so far, positioned at the first one.</summary>
        public MemoryStream Snapshot()
        {
            lock (_gate)
                return new MemoryStream(_written.ToArray());
        }

        /// <summary>The next flush waits for <see cref="ReleaseFlush"/>; the returned task completes once it does.</summary>
        public Task HoldNextFlush()
        {
            lock (_gate)
            {
                _held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                return _held.Task;
            }
        }

        public void ReleaseFlush()
        {
            lock (_gate)
                _release?.TrySetResult(true);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                // The request is written whole and nothing else is written before its response arrived.
                if (_requestDone)
                    _written.Write(buffer, offset, count);
                else
                    _requestDone = EndsRequest(buffer, offset, count);
            }

            return base.WriteAsync(buffer, offset, count, cancellationToken);
        }

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            Task release = null;
            lock (_gate)
            {
                if (_held != null && _held.TrySetResult(true))
                    release = _release.Task;
            }

            if (release != null)
                await release.ConfigureAwait(false);

            await base.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        private static bool EndsRequest(byte[] buffer, int offset, int count)
        {
            return count >= 4 &&
                buffer[offset + count - 4] == '\r' && buffer[offset + count - 3] == '\n' &&
                buffer[offset + count - 2] == '\r' && buffer[offset + count - 1] == '\n';
        }

        /// <summary>
        /// Sends one binary message over a real connection and returns the frames it wrote. With
        /// <paramref name="compression"/>, permessage-deflate without context takeover is negotiated.
        /// </summary>
        internal static async Task<MemoryStream> SendBinaryAsync(
            byte[] payload,
            int fragmentationThreshold,
            PerMessageDeflateOptions compression = null)
        {
            ClientWireCaptureStream wire = null;
            using var peer = new InMemoryWebSocketPeer(inner => wire = new ClientWireCaptureStream(inner));
            var options = WebSocketReceiveBackpressureTests.CreateOptions(capacity: 4);
            options.FragmentationThreshold = fragmentationThreshold;
            if (compression != null)
            {
                options.WithCompression(compression);
                peer.HandshakeExtensionsHeader = DeflateHeader;
                peer.AllowedRsvMask = 0x40;
            }

            using var connection = new WebSocketConnection();
            await connection.ConnectAsync(new Uri("ws://localhost/wire-capture"), peer, options, CancellationToken.None)
                .ConfigureAwait(false);
            await connection.SendBinaryAsync(payload, CancellationToken.None).ConfigureAwait(false);
            return wire.Snapshot();
        }
    }
}
