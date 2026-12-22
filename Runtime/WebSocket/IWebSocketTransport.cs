using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// Creates a connected stream for WebSocket use.
    /// Ownership of the returned stream transfers to the caller.
    /// </summary>
    /// <remarks>
    /// <para>The stream contract the WebSocket connection relies on (#1159):</para>
    /// <list type="bullet">
    /// <item><description>The stream is a connected, bidirectional byte stream (after TCP, any proxy tunnel and TLS)
    /// on which the connection writes the RFC 6455 opening handshake itself; the transport sends nothing of the
    /// upgrade.</description></item>
    /// <item><description>One reader and one writer use it concurrently: the receive loop reads while sends, pings and
    /// the close frame write, each side serialized by the connection. The stream must support a read and a write in
    /// flight at the same time.</description></item>
    /// <item><description>Cancellation tokens passed to its reads and writes may be ignored (as Mono and IL2CPP
    /// <c>NetworkStream</c> do once a read is pending). The connection does not rely on them: it disposes the stream
    /// on cancellation, timeout and abort, so <see cref="IDisposable.Dispose"/> must fault a pending read or write
    /// promptly (#226) and may be called while one is in flight, from another thread, and more than once.</description></item>
    /// <item><description>The connection calls <see cref="Stream.FlushAsync(CancellationToken)"/> after each
    /// frame or handshake write; a buffering stream must send the bytes by then. A read returning 0 means the peer
    /// closed its sending side.</description></item>
    /// <item><description>The connection disposes the stream when it no longer needs it (close, failure, abort); the
    /// transport keeps no reference that outlives that disposal. Disposing the transport itself does not have to close streams it
    /// already returned.</description></item>
    /// </list>
    /// <para>The cleartext policy (<see cref="WebSocketConnectionOptions.AllowCleartext"/>) is applied by the
    /// connection before <see cref="ConnectAsync"/> is called (#1140).</para>
    /// <para>Lifetime (#1570): the side that obtained a transport disposes it. A client without a supplied transport
    /// calls <see cref="WebSocketTransportFactory.Create"/> for each connect (each reconnect attempt of a
    /// <see cref="ResilientWebSocketClient"/> included) and disposes that transport once: when the connect fails, at
    /// its next connect, or when the client is disposed. A registered factory therefore returns a new transport from
    /// every call. A transport the caller supplied to a client is used for all its connects and never disposed by
    /// the client; the caller disposes it after the last client that uses it. A transport per connect is kept
    /// because it is cheap (the built-in transport holds no connection of its own) and because a custom factory's
    /// transports may hold resources that rely on this disposal.</para>
    /// <para>WebGL: this interface is not the extension point for a browser WebSocket. It returns the raw byte
    /// stream on which the connection performs the RFC 6455 handshake and framing itself; the browser API does both
    /// internally and exposes no byte stream. WebGL support is planned (#130) as a separate
    /// <see cref="IWebSocketClient"/> implementation over the browser API.</para>
    /// </remarks>
    public interface IWebSocketTransport : IDisposable
    {
        /// <summary>Opens a stream to the host of <paramref name="uri"/>, through the proxy and TLS settings in <paramref name="options"/>, ready for the WebSocket upgrade. The caller owns and disposes the returned stream.</summary>
        Task<Stream> ConnectAsync(
            Uri uri,
            WebSocketConnectionOptions options,
            CancellationToken ct);
    }
}
