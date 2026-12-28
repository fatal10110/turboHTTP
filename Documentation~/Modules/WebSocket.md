# WebSocket Module

TurboHTTP includes an RFC 6455 WebSocket client on its raw socket transport. Frame reads and writes
use pooled buffers, but the receive path still allocates per message: every received message is a
`WebSocketMessage` object, text messages carry a decoded `string`, and the `OnMessage` handlers share one
detached copy (unless you opt into [pooled delivery](#pooled-delivery-opt-in)). A fragmented message may be
delivered in an array allocated at its exact size, so it can cost as much garbage as its payload. The protocol cases the client is checked against, and its documented deviations, are
listed under [Interop](#interop).

## Creating a Connection

Create a client with `WebSocketClient.Create(options)` and connect it to a `ws://` or `wss://` URI. `Create` validates and copies the options and binds them to the client: `ConnectAsync(uri)` connects with them (compression, reconnect policy, headers, limits), and options passed to `ConnectAsync(uri, options)` replace them for that connect. The raw-socket WebSocket transport (`TurboHTTP.WebSocket.Transport`) registers itself at startup, so no setup code is needed.

<!-- snippet: with CancellationToken ct = default; -->
```csharp
using TurboHTTP.WebSocket;

IWebSocketClient ws = WebSocketClient.Create(new WebSocketConnectionOptions());
await ws.ConnectAsync(new Uri("wss://echo.websocket.events"), ct);
// ... send and receive ...
await ws.CloseAsync(WebSocketCloseCode.NormalClosure, "bye", ct);
ws.Dispose();
```

`ConnectAsync` throws `ArgumentException` for a relative URI or one whose scheme is not `ws` or `wss`. That is an argument error: it raises neither `OnError` nor `OnClosed`. No call rejected for its arguments, its options or the client's state raises either event.

A connect attempt that fails or is canceled is reported by the `ConnectAsync` task. `WebSocketClient` also raises `OnError` and `OnClosed` on a thread-pool thread, never inside the `ConnectAsync` call, and before its task completes. The exception is `Abort`, which raises `OnClosed` itself before it returns, also for a connect in progress. An attempt that another `ConnectAsync` replaces before its `OnClosed` is raised (such as one made from an `OnError` handler), or whose client is disposed during the attempt, may raise no `OnClosed`, so reconnect from `OnClosed`, not from `OnError`. An `OnClosed` handler may call `ConnectAsync`: it should not block on the task, it should limit or delay its attempts, and the new attempt's events may be raised on another thread before the handler returns. `ResilientWebSocketClient` reports a failed initial connect only through the task.

On a connection that succeeds, `WebSocketClient` raises `OnMessage`, and the `OnClosed` of a connection that the server closes or that fails, only after the `OnConnected` handlers returned, and never on the stack of the `ConnectAsync` call. `OnClosed` can come earlier only when your own code ends the connection (`CloseAsync`, `Abort` or a new `ConnectAsync`) before those handlers returned. `OnError` is not ordered against `OnConnected`. No message is delivered while an `OnConnected` handler runs, so do not block on `ReceiveAsync` inside it (awaiting it is fine). `ResilientWebSocketClient` does not order `OnMessage` against `OnConnected`.

The `TurboHTTP.Unity.WebSocket` module adds `client.WebSocket(url)` on `UHttpClient`, which connects a client that raises its events on the Unity main thread and inherits these settings of the HTTP client:

<!-- snippet: with UHttpClient httpClient = null; -->
```csharp
using TurboHTTP.Unity.WebSocket;
using TurboHTTP.WebSocket;

IWebSocketClient ws = await httpClient.WebSocket("wss://echo.websocket.events");
ws.OnMessage += message => Debug.Log(message.Text);
```

`client.WebSocketBridge(url)` connects the same way (a string or a `Uri`, with or without the configure callback shown below) and returns `Task<UnityWebSocketBridge>`. Use it when you need a member that only the bridge has, such as `OnMessageDropped` or `ReceiveAsCoroutine`:

<!-- snippet: with UHttpClient httpClient = null; -->
```csharp
using TurboHTTP.Unity.WebSocket;

UnityWebSocketBridge bridge = await httpClient.WebSocketBridge("wss://echo.websocket.events");
bridge.OnMessageDropped += () => Debug.LogWarning("A WebSocket message was dropped");
```

What the connection inherits from `UHttpClientOptions`, and nothing else:

- `TlsBackend` and `AllowCleartext`.
- From `DefaultHeaders`, only `User-Agent`, `Accept-Language` and `Origin`. Every other default
  header stays on the HTTP client: credentials (`Authorization`, `Cookie`, API-key headers) are never
  forwarded, to the `BaseUrl` origin or any other host, and `Proxy-Authorization`, hop-by-hop and
  handshake headers (`Host`, `Connection`, `Upgrade`, `Sec-WebSocket-*`) are never copied.
- `Proxy`: the proxy is chosen for the WebSocket URL as for an HTTP request to the same host and port
  (`wss` as `https`), so `BypassList` (all its rule forms) and, unless
  `UseEnvironmentVariables = false`, `HTTP_PROXY`/`HTTPS_PROXY`/`NO_PROXY` apply. In `NO_PROXY` (not in
  `BypassList`) a lone `*` bypasses the proxy for every host and a bare domain (`example.com`) also
  matches its subdomains; the variables are read once per `UHttpClient`. The proxy
  credentials are sent only when `AllowPlaintextProxyAuth` is `true` (the leg to an `http://` proxy
  is cleartext). A proxy variable that names a non-`http://` proxy fails with `UHttpException`. A
  `user:password@` part in `HTTP_PROXY`/`HTTPS_PROXY` becomes the proxy credentials only when
  `AllowPlaintextProxyAuth` is `true`; otherwise `client.WebSocket()` fails with `UHttpException`
  (`InvalidRequest`), and the userinfo is never kept in the proxy address (see [Transport](Transport.md#proxies)).

Every other option keeps its `WebSocketConnectionOptions` default (`UHttpClientOptions` has no
DNS, connect or handshake timeout). To change one (timeouts, subprotocols, a header such as a token
for the WebSocket host), pass a callback; it runs with the inherited values already set:

<!-- snippet: with UHttpClient httpClient = null; -->
```csharp
using TurboHTTP.Unity.WebSocket;
using TurboHTTP.WebSocket;

IWebSocketClient ws = await httpClient.WebSocket("wss://echo.websocket.events", options =>
{
    options.HandshakeTimeout = TimeSpan.FromSeconds(5);
    options.SubProtocols = new[] { "chat" };
});
```

A null client, URL or callback, or a relative URI, throws at the call (`ArgumentException`), not
through the returned task. You can also create the client with `WebSocketClient.Create(options)`
and wrap it in `new UnityWebSocketBridge(client)` for main-thread events.

**Subscription order.** The task completes once the handshake has, so `OnConnected` has already
been raised and a handler you attach afterwards does not see it: the returned client is open. Messages
are not lost before you subscribe: the client holds the messages received before the first
`OnMessage` subscription (at most 100 messages or 8 MB, oldest dropped first with
`OnMessageDropped`) and delivers them, in order, to that subscriber. The hold also ends, and its
messages are disposed, when you start pulling instead (`ReceiveAsync`, `ReceiveAllAsync`,
`ReceiveAsCoroutine`, whose queue already has them) and when you dispose the client. If the connect
fails, the created client is disposed before the exception reaches you. With
[`DeliverPooledMessages`](#pooled-delivery-opt-in) the pull queue does not have the held messages: a pull
receive drops them, and each raises `OnMessageDropped`.

### Main-thread delivery under load

`UnityWebSocketBridge` (and so `UnityWebSocketClient`) posts each event to `MainThreadDispatcher`. A callback that is raised on the main thread is queued too, not run inline: it is delivered at the next dispatcher drain, in the order the events were raised.
When its user queue is full (`MainThreadDispatcherSettings.UserQueueCapacity`, policy
`BackpressurePolicy`), message, metrics, quality and reconnect callbacks are dropped: a dropped
message is disposed, `OnMessageDropped` is raised on the thread that saw the drop, and at most one
warning (with the drop count since the previous one) is logged every 10 seconds. `OnConnected` and `OnClosed` are never dropped and keep their order: when the user queue is full they wait
in a lifecycle lane and run after the messages queued before them (and before anything raised later),
instead of overtaking those messages. `OnError` still takes the dispatcher's control lane when the user
queue rejects or evicts it, with at most 32 errors waiting there at once, so under saturation it can
arrive before older queued messages. Work the
user queue does not run fails with `MainThreadDispatchRejectedException` (its `Reason` says why),
including work evicted by `DropOldest`.

With [`DeliverPooledMessages`](#pooled-delivery-opt-in) the bridge takes its own hold on each message: the data
stays valid until the main-thread handlers have returned or thrown, and the bridge then disposes the message.

`UnityWebSocketClient` raises `OnDisconnectedEvent` exactly once per connection, also when the close
fails or times out (code 1006). `Connect` while a `Disconnect` is still closing the previous
connection (for example pause, then resume) waits for that close; `Disconnect` during a connect
cancels it. No UnityEvent is raised after the component is destroyed.

`UnityWebSocketClient.ConfigureOptions` adjusts the options of each connect, for what the inspector does
not offer: request headers, the TLS backend, a proxy, a reconnect policy, timeouts and limits. It gets new
options that already hold the inspector settings, so what it sets wins. It runs synchronously inside
`ConnectAsync`, on the thread that called it, once per connect attempt. It is not called when the component
is already connected or connecting, and automatic reconnects (Auto Reconnect) reuse the options of the
connect they follow without calling it again. Auto Connect connects in `OnEnable`, so for a component in a
scene turn Auto Connect off and call `Connect()` after you set it. The callback is never serialized: set
credentials in it, read at run time, rather than in a serialized field. If it throws, the connect fails with
`InvalidOperationException`, whose inner exception is the one thrown; the logged error names only its type.

The component's `OnClosed` (a C# event, not shown in the inspector) is raised on the main thread right after
`OnDisconnectedEvent`, exactly as often. Its `UnityWebSocketCloseReason` has the close `Code` (1006 when the
connection ended without a closing handshake) and a `Description`. The description can be text the server
sent: treat it as untrusted input and do not show it to end users.

`ReceiveAsCoroutine` returns a `UnityWebSocketReceiveCoroutine`. Unity does not dispose a coroutine
it stops, so call `Dispose()` on the handle when you `StopCoroutine` it; destroying the callback owner
or canceling the token ends it without that call. Without an `onError` callback, a failure of the receive loop is logged with `Debug.LogException`.

### Cleartext (`ws://`)

`ws://` URIs and `http://` proxies are cleartext. They are refused before any socket is opened
(`WebSocketError.CleartextNotPermitted`) unless `WebSocketConnectionOptions.AllowCleartext` is
`true` and the platform policy permits the host. The option defaults to `false` on iOS and Android
players and `true` in the Editor and on desktop. Proxy Basic credentials are sent only when the
proxy's 407 offers `Basic`, and only when cleartext is allowed and
`WebSocketProxySettings.AllowPlaintextProxyAuth` is `true` (copied from
`ProxySettings.AllowPlaintextProxyAuth` by `WebSocketProxySettings.FromProxySettings`; `true` for
settings made with the `WebSocketProxySettings` constructor). A proxy that closes the connection after its 407, or sends a chunked 407 body, is handled by reconnecting with the credentials. See PlatformNotes, "Cleartext traffic".

### Socket I/O mode

`WebSocketConnectionOptions.SocketIoMode` selects the socket I/O of the connection, for `ws://` and `wss://`, direct or through a proxy. `NetworkStream` is the default. `PollSelect` runs one thread per open connection, which wakes about 50 times per second even when no message arrives, so use it for a few connections; code that continues after an `await` without a synchronization context can run on that thread, and the connection receives nothing while it blocks. `Saea` allocates less. `Saea` and `PollSelect` are not yet validated for WebSocket on an IL2CPP player (#2012).

The option is separate from `ConnectionPool.SocketIoMode` of an HTTP client, which covers HTTP only: `client.WebSocket(...)` keeps `NetworkStream` unless the configure callback sets the option. The built-in `RawSocketWebSocketTransport` honours it; a custom transport may ignore it.

## Sending and Receiving

### Sending

<!-- snippet: with IWebSocketClient ws = null; -->
```csharp
using TurboHTTP.WebSocket;

await ws.SendAsync("Hello World");                       // text frame

byte[] data = { 1, 2, 3 };
await ws.SendAsync(data);                                // binary frame
await ws.SendAsync(new ReadOnlyMemory<byte>(data, 0, 2));
```

A send does not move its work to another thread: UTF-8 encoding, compression (with permessage-deflate negotiated) and masking run on the calling thread until the send first has to wait, for another send or for a stream write, and all of it does when nothing waits. The time grows with the message, so do not send a large message from the Unity main thread, also not through `UnityWebSocketClient`; send it from a thread-pool thread.

### Receiving

Pull messages with `ReceiveAsync` (one message) or `ReceiveAllAsync` (an async stream). A `WebSocketMessage` holds a leased payload buffer and is `IDisposable`: dispose it once you have consumed it. `ReceiveAllAsync` holds the receive side of the client from the start of an enumeration until the enumerator is disposed (the `await foreach` ends); creating the sequence takes nothing.

<!-- snippet: with IWebSocketClient ws = null; CancellationToken ct = default; -->
```csharp
using TurboHTTP.WebSocket;

while (ws.State == WebSocketState.Open)
{
    using WebSocketMessage message = await ws.ReceiveAsync(ct);
    if (message.IsText)
        Debug.Log($"Received: {message.Text}");
    else
        Debug.Log($"Received {message.Length} bytes");
}
```

Messages that arrived before the server's close frame stay readable after `State` becomes `Closed`:
`ReceiveAsync` returns them in order and only then throws `WebSocketException` with
`WebSocketError.ConnectionClosed` and the server's close code. A loop that must not miss the last
messages reads until that exception instead of testing `State`.

### Events vs. `ReceiveAsync`

`WebSocketClient` and `ResilientWebSocketClient` deliver messages through the `OnMessage` event, the
pull API (`ReceiveAsync` / `ReceiveAllAsync`), or both:

- **Event-only** (handlers on `OnMessage`, no pulling): every message is raised through the event and
  receiving never waits on the pull queue, so the client keeps reading the socket and answering
  ping/pong/close frames no matter how many messages arrive. Handlers run one message at a time; while a
  handler is still running, the next message waits in hand-off and reading from the socket pauses, so keep
  handlers short (or post the work elsewhere). `UnityWebSocketClient` and `UnityWebSocketBridge` work this way.
- **Pull-only** (no `OnMessage` handler): messages are queued losslessly, up to
  `WebSocketConnectionOptions.ReceiveQueueCapacity` messages (default 100) and
  `ReceiveQueueMaxBytes` payload bytes (default 8 MB). When either budget is reached, reading
  from the socket pauses until you call `ReceiveAsync` again (TCP backpressure). The keep-alive pong
  timeout is not charged while reading is paused. An empty queue always accepts one message, so a
  message up to `MaxMessageSize` is delivered even when it is larger than `ReceiveQueueMaxBytes`.
  Both clients hold a single delivery queue (the resilient client keeps it across reconnects); the
  connection hands messages to it through a one-message slot. A stalled consumer therefore holds one
  budget plus at most three messages in hand-off: the one being delivered to the queue, the one in the
  connection's slot and the one the paused socket reader has just assembled.
- **Mixed** (handlers subscribed and `ReceiveAsync` used): every message is raised through the event,
  and the pull queue keeps only the most recent messages that fit `ReceiveQueueCapacity` and
  `ReceiveQueueMaxBytes`; older unread messages are discarded. The handlers share one detached copy of the
  message.

With `OnMessage` handlers subscribed, `OnClosed` follows the `OnMessage` of every message received before
the peer's Close frame, so a handler never sees a message after the close (RFC 6455 section 7.1.4). A pull
consumer is not cut off by `OnClosed`: `ReceiveAsync` can still read the messages that were queued before
the connection closed, as described under "Receiving".

Keep-alive (`PingInterval`, default 25 s; `PongTimeout`, default 10 s) treats any bytes arriving from the
server as a sign of life, so a large message on a slow link does not end the connection while it is still
arriving. A ping that cannot be sent within `PongTimeout` because the server stopped reading ends the
connection with `WebSocketError.PongTimeout`, and the send that was stuck fails. A pong timeout is checked
again after a short grace period (at most one second) before the connection is closed, and
in Unity players app resume is reported to every connection (`WebSocketClient`,
`ResilientWebSocketClient` and `UnityWebSocketClient` alike), so time spent suspended does not count against
the timeout. The round-trip time in `WebSocketMetrics` is measured only from Pongs that echo the keep-alive Ping the client sent. The metrics update that a send triggers is raised after the send lock has been released. `WebSocketConnectionOptions.EnableMetrics` (default `true`) turns metrics collection off: the connection then counts nothing, `Metrics` returns `default(WebSocketMetrics)` (every counter and duration zero), `OnMetricsUpdated` is never raised, and `MetricsUpdateMessageInterval` and `MetricsUpdateInterval` have no effect.

**Metrics and quality events.** `WebSocketClient.OnMetricsUpdated` and `OnConnectionQualityChanged` (and `WebSocketConnection.MetricsUpdated` and `ConnectionQualityChanged`) are raised on a background diagnostics worker, never on the receive loop, so a slow handler no longer delays Pong replies or message reads. One handler runs at a time. Snapshots arrive in the order they were taken, and while a handler runs a newer snapshot replaces the pending ones, so a handler may see fewer updates than were taken; a quality change that a newer one supersedes is coalesced. Nothing posted after the close, or still pending when it happens, is raised; a value the worker had already taken may still be raised once. The Unity bridge still delivers on the main thread. `MetricsUpdateInterval` may be shorter than a millisecond: sub-millisecond intervals now work on Mono and IL2CPP.

**Connection quality** (experimental, not yet device-verified on IL2CPP, #104). The link is rated only when `WebSocketConnectionOptions.EnableHealthMonitoring` is `true` (default `false`); otherwise `OnConnectionQualityChanged` is not raised. The average round-trip time and the jitter of the last 10 round trips are each placed in an absolute band, and the worse of the two is the `ConnectionQuality`. The default limits are inclusive:

| `ConnectionQuality` | Average round trip | Jitter |
| --- | --- | --- |
| `Excellent` | up to 100 ms | up to 50 ms |
| `Good` | up to 250 ms | up to 125 ms |
| `Fair` | up to 500 ms | up to 250 ms |
| `Poor` | up to 1 s | up to 500 ms |
| `Critical` | above 1 s | above 500 ms |

The trend is secondary. While the average is at least twice the connection's baseline (the mean of its first 3 round trips) and at least 50 ms above it, the round-trip band counts one worse, down to `Critical`. The trend does not move the jitter band and never improves the quality.

The quality is `Unknown` until 3 round trips are measured. Only keep-alive Pings measure them, about one per `PingInterval` (default 25 s), so with the default interval the first verdict takes about 75 s. With `PingInterval` zero there is never a verdict. With `EnableMetrics = false` quality is still rated, but the health snapshot's `RecentThroughput` stays 0.

To change the limits, set `WebSocketConnectionOptions.QualityBands` (default `ConnectionQualityBands.Default`; `null` is rejected). The `ConnectionQualityBands` constructor takes eight optional `TimeSpan` limits, `excellentMaxRtt` to `poorMaxRtt` and `excellentMaxJitter` to `poorMaxJitter`. Each must be greater than zero and must not decrease from Excellent to Poor, or it throws `ArgumentOutOfRangeException`. Set all four jitter limits to `TimeSpan.MaxValue` to ignore jitter.

`IdleTimeout` (default zero: disabled) closes a connection that sent and received no application message
for that long, whatever `PingInterval` is; pings and pongs do not count as activity. The client sends a
Close frame with 1001 (Going Away) and the connection ends with `WebSocketError.ConnectionClosed`; if the
Close cannot be written within `CloseHandshakeTimeout`, the connection is aborted.

#### Pooled delivery (opt-in)

`WebSocketConnectionOptions.DeliverPooledMessages` (default `false`) raises `OnMessage` with the received, pooled
message itself instead of a copy. It is meant for event-only consumers that read each message inside the handler:

- `WebSocketMessage.Data` is valid only until the `OnMessage` handlers return or throw (an `async void` handler
  returns at its first incomplete `await`). The message is then disposed and its buffer is reused, so a handler
  that keeps the payload must copy it (`CreateDetachedCopy`). `Text` is a string of its own and may be kept.
- All handlers get the same message, so one that disposes it empties it for the handlers after it.
- While a handler is subscribed, the pull queue gets nothing until the first `ReceiveAsync` or `ReceiveAllAsync`
  read of the connection (of the session, for a `ResilientWebSocketClient`): messages before it are raised through
  `OnMessage` only. From then on the queue gets a copy of each message, with the limits and drop-oldest rule above.
- Messages received while no handler is subscribed are queued as usual and keep their pooled buffers until a
  receive takes them or the connection (or session) ends, so subscribe before `ConnectAsync`.
- `UnityWebSocketBridge` always counts as a subscribed handler. A pull consumer behind it should leave the option off.

### Closing and disposing

`CloseAsync` sends a Close frame and waits for the peer's Close for at most `CloseHandshakeTimeout`. The time bound also holds when the peer stops reading: if the Close frame cannot be written because the TCP send window is full, the client closes the TCP connection when the budget ends (RFC 6455 section 7.1.1), and the connection ends `Closed` with `WebSocketCloseCode.AbnormalClosure` instead of hanging. A `CloseAsync` ended by your own cancellation token aborts the connection the same way and throws `OperationCanceledException`. `DisposeAsync` first tries a graceful close with the same budget, `CloseHandshakeTimeout`, or 5 seconds when it is zero; it never throws and returns within about that budget even when the peer has stopped reading. The same budget applies to the Close frame the client sends in reply when the peer closes first. `CloseHandshakeTimeout = TimeSpan.Zero` means no limit: only your cancellation token, `Abort` or disposal ends a close. A server that closes the TCP connection after your Close frame without sending its own Close frame is reported as `WebSocketCloseCode.AbnormalClosure` (1006). Once the server's Close frame has been received, its code is the close code even if your reply cannot be written, and that is not an `OnError`. After `CloseAsync` has started, a message that arrives and does not fit the receive queue is dropped; messages already queued stay readable.

`CloseHandshakeTimeout`, `HandshakeTimeout`, `PingInterval`, `PongTimeout` and `ConnectTimeout`, and the `maxDelay` of `WebSocketReconnectPolicy`, accept at most `int.MaxValue` milliseconds (about 24.8 days); `Validate` (and the policy constructor) reject a larger value. `TimeSpan.Zero` is the spelling for "no limit" where a limit can be switched off (`CloseHandshakeTimeout`; zero turns `PingInterval` and `PongTimeout` checking off), and `Timeout.InfiniteTimeSpan` switches `ConnectTimeout` off.

### Custom transports

`WebSocketTransportFactory.Register(...)` installs your own `IWebSocketTransport` factory. It takes precedence over the built-in raw-socket default, and the startup bootstrap (`RawSocketWebSocketTransport.EnsureRegistered`) never replaces it; the last registration wins. The cleartext policy (`AllowCleartext` and the platform policy) is enforced by the connection before any transport is called, so a custom transport cannot open a `ws://` connection or an `http://` proxy leg that the policy refuses.

The client calls the registered factory once per connect attempt and disposes the transport it got, so the factory must return a new transport from every call. It never disposes a transport that you pass to the `WebSocketClient` constructor or to `WebSocketClient.Create`. A custom `IWebSocketTransport` is not the way to support WebGL, because a browser WebSocket exposes no byte stream; WebGL is planned as a separate `IWebSocketClient` implementation (#130).

### Message size limits

`MaxMessageSize` (default 4 MB) bounds every received message: single-frame, reassembled from
fragments, and after decompression. `MaxFrameSize` (default 4 MB) bounds one received frame. The
frame limit the connection applies is the smaller of `MaxFrameSize` and `MaxMessageSize` (a frame cannot
exceed its message), so lowering `MaxMessageSize` alone also lowers it and `Validate` does not reject a
larger `MaxFrameSize`. `FragmentationThreshold` (default 64 KB) sizes the frames the client sends and is
independent of `MaxFrameSize`, which bounds received frames only. A frame or message over its limit is
rejected from its header, before the payload is read, and the connection closes with code 1009
(Message Too Big). `MaxFragmentCount` (default 4096) bounds how many frames one message may arrive in:
RFC 6455 sets no fragment limit and `MaxMessageSize` already bounds the bytes, so this only stops a
message that never ends in empty or tiny fragments. The default admits a 4 MB message in 1 KB frames;
raise it together with `MaxMessageSize` for peers that send large messages in small frames
(`MaxMessageSize <= min(MaxFrameSize, MaxMessageSize) * MaxFragmentCount` must hold). The fragment past the limit closes the
connection with 1009. While a fragmented message is being received, the arrays that hold it take at most twice
its size, so at most 2x `MaxMessageSize` per connection (array headers, the receive buffer, and the decoded text
or inflated copy of a message are not counted).

### Cancelling a send

The `CancellationToken` passed to a send can cancel the send before its first byte is written (for
example while it waits for another send to finish); the connection stays open. Once a frame is on the
wire, a partial message cannot be recovered (RFC 6455 sections 5.2 and 5.4), so cancelling or failing
the send from that point aborts the connection (local close code 1006) and throws a
`WebSocketException` with `WebSocketError.SendFailed`.

A send before the client has connected (state `None`, or `Connecting` during the first connect) throws
`InvalidOperationException`. A send on a connection that is closing, closed, or being replaced by a
reconnect throws `WebSocketException` with `WebSocketError.ConnectionClosed` and the close code and
reason when they are known.

## Reconnection & Resilience

Set a `WebSocketReconnectPolicy` on the connection options and `WebSocketClient.Create` returns a `ResilientWebSocketClient` bound to those options, which reconnects with exponential backoff and jitter. The reconnect events `OnReconnecting` and `OnReconnected` are not on `IWebSocketClient` but on `IWebSocketReconnectEvents`, which `ResilientWebSocketClient` implements. Test for that interface instead of casting to the concrete type, so a decorator that implements it keeps the events.

<!-- snippet: with CancellationToken ct = default; -->
```csharp
using TurboHTTP.WebSocket;

var options = new WebSocketConnectionOptions
{
    ReconnectPolicy = new WebSocketReconnectPolicy(maxRetries: 5, initialDelay: TimeSpan.FromSeconds(1))
};
IWebSocketClient ws = WebSocketClient.Create(options);

if (ws is IWebSocketReconnectEvents reconnect)
{
    reconnect.OnReconnecting += (attempt, delay) => Debug.Log($"Reconnecting (attempt {attempt}) in {delay.TotalSeconds:F1}s");
    reconnect.OnReconnected += () => Debug.Log("Reconnected!");
}

ws.OnClosed += (code, reason) => Debug.Log($"Closed: {code} {reason}");

await ws.ConnectAsync(new Uri("wss://api.example.com/stream"), ct);
```

While a reconnect is in progress `State` is `Connecting` and `ConnectAsync` throws
`InvalidOperationException`; call `CloseAsync` or `Abort` first to start a new session. `OnClosed` is raised
once the retries are exhausted (or the loop fails), after the loop has stopped, so an `OnClosed` handler may
call `ConnectAsync`.

`WebSocketReconnectPolicy.Default`, `.Infinite` and `.None` are ready-made policies. Unless you pass your
own `reconnectOnCloseCode` predicate to the policy constructor, a closed connection reconnects on close
codes 1001, 1006, 1011, 1012 and 1013.

`ResilientWebSocketClient.CloseAsync` throws for an invalid close code without closing the connection. A
close that fails for another reason aborts the connection and raises `OnClosed` (1006) before the exception
is rethrown.

A failed connect reports its cause in `WebSocketException.Error` and in `HttpError.Type`, as HTTP requests
do: `Timeout` (the handshake or connect timeout expired; `UHttpErrorType.Timeout`), `CertificateError`
(the server certificate was rejected; `UHttpErrorType.CertificateError`), `DnsResolutionFailed`,
`HandshakeFailed` without a status code (TLS negotiation or platform failure; `UHttpErrorType.TlsError`),
`InvalidRequest` (for example an invalid custom header or a missing TLS backend), and `HandshakeFailed` with the server's
status in `HandshakeStatusCode` and `HttpError.StatusCode`. `IsRetryable()` follows the HTTP error model.
A failed proxy CONNECT (`ProxyTunnelFailed`) also carries the proxy's `HttpError.StatusCode` and a redacted copy of its reply headers in `HttpError.ResponseHeaders`; `IsRetryable()` is then true only for 500, 502, 503 and 504 (the same rule applies to a handshake rejection), and a 4xx from the proxy other than 408 and 429 stops `ResilientWebSocketClient` reconnects (as a 4xx handshake rejection does; 408 and 429 do not). A CONNECT 407 body over 64 KB is not drained: the authenticated CONNECT goes out on a new proxy connection.
The resilient client stops reconnecting on failures that repeat on every attempt: a rejected certificate,
an invalid request, a cleartext refusal, a 407 from the proxy, a 3xx handshake answer (redirects are not
followed; the target is in `WebSocketException.HandshakeLocation`) and a 4xx handshake rejection other than
408 and 429. TLS failures that repeat the same way are not retried either: a missing TLS backend
(`InvalidRequest`) and TLS negotiation or platform failures (`HandshakeFailed`, see "TLS failures" below).
Protocol violations from the server keep their specific error (`InvalidFrame`, `ReservedOpcode`,
`MaskedServerFrame`, `InvalidUtf8`, ...).

## Proxies, TLS and limits

`WebSocketConnectionOptions.ProxySettings` (a `WebSocketProxySettings`) routes the connection through an HTTP CONNECT proxy. `WebSocketProxySettings.FromProxySettings(settings)` builds it from the `ProxySettings` an HTTP client uses (address, credentials, `BypassList`, `AllowPlaintextProxyAuth`); it does not read `HTTP_PROXY`/`NO_PROXY`, so pass `ProxyEnvironmentResolver.Resolve(target, settings)` to apply them (in `NO_PROXY`, unlike in `BypassList`, a lone `*` bypasses every host and a bare domain also matches its subdomains). `ProxyCredentials` rejects a user name containing `:` and any control character in the user name or password with `ArgumentException`, because Basic authentication joins them with `:` (RFC 7617 section 2). Its `BypassList` follows the HTTP rules (`ProxyBypassMatcher`): exact names, `.domain`, `*.domain`, CIDR, IPv6 with or without brackets, and an optional `:port`. `TlsBackend` selects the TLS provider with the same rules as HTTP (see [Transport](Transport.md)); left at `Auto`, the backend passed to the `RawSocketWebSocketTransport` constructor applies; `MaxMessageSize`, `MaxFrameSize` and the receive-queue bounds cap what a peer can make the client buffer.

### Custom TLS provider

`WebSocketConnectionOptions.TlsProvider` (typed `object`; the expected type is `TurboHTTP.Transport.Tls.ITlsProvider`) replaces the built-in TLS providers for `wss://` connections made with those options. The connection trusts whatever stream the provider returns: no other layer checks the server again. The provider alone must therefore:

*   validate the certificate chain up to a trusted anchor;
*   validate the host name against the leaf certificate, using `subjectAltName` only (RFC 9525 section 6);
*   enforce TLS 1.2 or newer;
*   keep the handshake bounded and honor the cancellation token passed to it (`HandshakeTimeout`) even when the peer stalls.

A provider that accepts every certificate, for example one written for local testing, leaves the connection unauthenticated. Leave `TlsProvider` as `null` and choose a built-in provider with `TlsBackend` unless you need a TLS implementation of your own: the built-in providers can only be selected, not relaxed, and this option is not a way to add trust exceptions or certificate pinning (#117). The HTTP client (`UHttpClientOptions`) has no custom TLS provider option.

### TLS failures

For `wss://` the failure types follow the HTTP client: only a certificate verdict is
`WebSocketError.CertificateError`. TLS negotiation and platform failures are
`WebSocketError.HandshakeFailed` without a status code, with `HttpError.Type` `UHttpErrorType.TlsError`. A TLS backend the build lacks, or
`TlsBackend.BouncyCastle` on Linux (where BouncyCastle is unavailable), fails with
`WebSocketError.InvalidRequest` before the client connects. `ResilientWebSocketClient` does not reconnect
on any of these. See [Transport](Transport.md#tls-failures) and PlatformNotes.

### Custom upgrade-request headers

`WebSocketConnectionOptions.CustomHeaders` (and the headers set through the Unity WebSocket options) are added to the upgrade request after validation. These names are reserved, compared case-insensitively, because the client writes them itself: `Host`, `Connection`, `Upgrade`, `Sec-WebSocket-Key`, `Sec-WebSocket-Version`, `Sec-WebSocket-Protocol` (set subprotocols through `SubProtocols`), `Sec-WebSocket-Extensions`, `Content-Length` and `Transfer-Encoding`. A name must be an RFC 9110 token. A value must be ASCII without control characters (HTAB is allowed inside) and without leading or trailing whitespace. A violation makes `ConnectAsync` fail with `WebSocketException` (`WebSocketError.InvalidRequest`) whose `InnerException` is the `ArgumentException`. The check runs after the TCP, TLS and proxy CONNECT setup and before any byte of the upgrade request is written, so nothing a caller can inject reaches the server.

### Handshake response limits

The HTTP upgrade response is read with the same field rules as HTTP/1.1 responses: a malformed status
line, a header line that starts with whitespace right after the status line, whitespace before a header colon, a header name that is not a token, or a control
character in a value fails the handshake with `WebSocketError.HandshakeFailed`. A folded header line (obs-fold) later in the head is unfolded, with one space per fold (RFC 9112 section 5.2), and is not a failure. Each response line may
be up to 8192 bytes, and the whole response head (status line, headers and the blank line) up to
`WebSocketConnectionOptions.MaxHandshakeHeaderBytes` (default 8192, range 1024 to 1048576). Raise it for
servers or gateways that send large headers, such as several big `Set-Cookie` fields.

## Extensions & Compression

The Phase 18a features are **experimental**: extensions and permessage-deflate (`WithCompression`),
`ReceiveAllAsync`, metrics (`WebSocketMetrics`), health monitoring (`WebSocketHealthMonitor`), HTTP CONNECT
proxy tunneling (`WebSocketProxySettings`) and the typed serializers (`IWebSocketMessageSerializer<T>`,
`JsonWebSocketSerializer<T>`). Their XML docs say so. They have passed Editor (Mono) validation only and are
not yet device-verified on IL2CPP (#104, #99).

Per-Message Deflate (`permessage-deflate`, RFC 7692) is opt-in and **experimental**: its verification
gates are still open (issue #104), so treat it as unvalidated for production traffic until they close.
Compression is verified only in the Editor on Mono, where the managed `SyncFlushDeflater` compresses
outgoing messages (#295); it is not yet device-verified on IL2CPP. Context takeover (below), and the changes
it made to that encoder, have been tested on .NET 8 only, not on Unity (#1097). The same holds for the managed
decoder that inflates every inbound message (#2021).

```csharp
using TurboHTTP.WebSocket;

var options = new WebSocketConnectionOptions().WithCompression();          // optional
var strict = new WebSocketConnectionOptions().WithRequiredCompression();   // close 1010 if declined
```

Inbound messages are decompressed up to the `MaxMessageSize` in effect when the connection opens, so it
may be set before or after `WithCompression`. An extension you construct yourself
(`new PerMessageDeflateExtension(options, maxMessageSize)`) keeps the limit you pass, unless it is above the connection's `MaxMessageSize`: it is then lowered to that, because the connection rejects a larger message anyway. A compressed
message that cannot be decompressed, or that ends inside a DEFLATE block, fails the connection with close code 1007
(`WebSocketError.DecompressionFailed`). A built-in managed decoder inflates inbound messages on every runtime.

By default the client offers `server_no_context_takeover` and requires it in the server's response, and offers
`client_no_context_takeover`: every message is compressed on its own. For many small messages that resemble each
other, allow context takeover (RFC 7692 section 7.1.1):

```csharp
using TurboHTTP.WebSocket;

var options = new WebSocketConnectionOptions().WithCompression(new PerMessageDeflateOptions(
    clientNoContextTakeover: false,   // keep the window for outgoing messages
    serverNoContextTakeover: false,   // let the server keep its window
    compressionThreshold: 0));        // the default, 128 bytes, would send smaller messages uncompressed
```

A message may then refer to the last 32 KB of earlier ones: JSON updates of about 94 bytes that differ only in
their numbers take about 15 bytes each instead of 84 (100 messages, measured on .NET 8). The server can still
decline either direction in its response. The cost:

- Each open connection holds about 224 KB for outbound and 37 KB for inbound messages, from the first compressed
  message in that direction until it closes (measured on .NET 8).
- Large messages that do not resemble each other can get bigger than without context takeover: the built-in
  encoder that keeps the outbound window uses fixed Huffman codes (100 KB of JSON: 30.5 KB instead of 20.3 KB,
  measured on .NET 8).
- With `wss://`, the length of a compressed message can reveal whether it repeats earlier ones (RFC 7692
  section 8, the CRIME attack). Do not allow context takeover where one connection carries both secrets and text
  an attacker can choose.

The client never offers `client_max_window_bits` (outgoing compression always uses a 15-bit window), so a
response that sets it is rejected and `PerMessageDeflateOptions` only accepts `clientMaxWindowBits: 15`.

When the server's response does not include `client_no_context_takeover`, the server may keep one
inflater for all client messages (RFC 7692 section 7.2.2). Every compressed client message therefore
ends at a sync flush (RFC 7692 section 7.2.1), so such a server can keep its inflater. On runtimes
whose `DeflateStream` cannot write a sync flush (Unity Mono, and IL2CPP with the same class libraries
expected to behave the same), a built-in managed encoder with fixed Huffman codes compresses those
messages instead; its ratio is somewhat lower than `DeflateStream`'s. When the outbound window is kept,
this encoder compresses all outgoing messages, on every runtime. Incoming messages are always decompressed.

`PerMessageDeflateOptions.CompressionLevel` (0 to 9) uses one scheme for both outbound encoders: 0 means no compression (stored blocks), 1-3 means fastest (a match-chain length of 8 on the managed sync-flush encoder) and 4-9 means optimal (a chain of 32). The same level therefore means the same effort whichever encoder a message takes.

The handshake fails (`WebSocketError.ExtensionNegotiationFailed`, close code 1002) whenever the server
selects an extension the client did not offer, selects one twice, or uses parameters the client
cannot honour, whether compression is optional or required (RFC 6455 section 4.1). Raw extension
strings in `WebSocketConnectionOptions.Extensions` are not supported and fail `Validate`; register
extensions with `WithExtension` instead. Control frames with any RSV bit set close the connection
with 1002.

### Custom extensions

`IWebSocketExtension` (experimental, like the rest of this section) is the message-level extension contract. The connection calls the factory you register with `WithExtension` once per connection attempt, so each instance serves one connection.

*   **Threading.** `TransformOutbound` runs on the sending caller's thread under the connection's message lock (one outbound message at a time). `TransformInbound` runs on the receive loop (one inbound message at a time). The two can run concurrently on the same instance, so state shared by both directions needs its own synchronization.
*   **Ownership.** The `IMemoryOwner<byte>` a transform returns is owned and disposed by the connection, exactly once; do not use it afterwards. `null` means the payload is unchanged. Only TurboHTTP's internal pooled owner is handed to the application without a copy: any other owner is copied into a pooled buffer and then disposed.
*   **Reset and Dispose.** `Reset()` is called once, when the connection releases its negotiated extensions after it closed, failed or was disposed, immediately before `Dispose()`. It is not called between messages, and not for an instance the server did not select.
*   **`IWebSocketLimitAwareExtension`** (experimental) is an optional companion: the connection calls `ApplyMessageLimit(int maxMessageSize)` once, on the connecting thread, right after the factory created the extension and before `BuildOffers` and any transform. A size-changing extension, such as a decompressor, uses it to stop producing output past the limit instead of relying on the connection's check after the transform returned (a result over `MaxMessageSize` fails the connection with `DecompressedMessageTooLarge`, close code 1009). An exception thrown there fails the connect.

### Interop

The client is checked against the [Autobahn testsuite](https://github.com/crossbario/autobahn-testsuite)
fuzzing server (framing, ping/pong, reserved bits, opcodes, fragmentation, UTF-8, close handling,
limits and `permessage-deflate`). Cases that need a parameter the client declines by design (above)
fail the handshake on purpose. The gate, its results and every documented exception are in
`Tools~/autobahn/README.md` in the package repository.
