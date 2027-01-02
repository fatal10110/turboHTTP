using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Core
{
    /// <summary>
    /// Mutable HTTP request.
    /// Instances created via <see cref="UHttpClient.CreateRequest"/> are owned by that client for a single
    /// lease: <see cref="Dispose"/> (or <see cref="SendBufferedAsync"/>/<see cref="SendStreamingAsync"/>,
    /// which dispose the request when the send completes) ends the lease. A request is never reused after
    /// its lease ends, so any later mutation or send through a stale reference throws
    /// <see cref="ObjectDisposedException"/>.
    /// </summary>
    public sealed class UHttpRequest : IDisposable
    {
        private readonly UHttpClient _leaseOwner;
        private readonly HttpHeaders _headers;

        // The metadata (#120): _metadata once this request has a dictionary of its own, and until then
        // _sharedMetadata, the defaults every request of the client shares. Nobody writes the shared one, and it
        // never leaves the library (MetadataView). One of the two is always set. _metadata is published once with
        // Interlocked.CompareExchange (OwnMetadata), because the Metadata getter may run on several threads.
        private Dictionary<string, object> _metadata;
        private readonly Dictionary<string, object> _sharedMetadata;

        // Lease state of a client-created request (_leaseOwner != null). All flags are ints accessed only
        // through Interlocked/Volatile (no lock). A lease is one-shot: _isLeased is 1 from construction until
        // TryCompleteLease CASes it to 0 exactly once, and nothing ever sets it back to 1, so a stale
        // reference can never observe a later lease (#62). _disposeRequested is CASed 0->1 once by Dispose.
        // _sendInProgress is owned by BeginSend/EndSend of the single in-flight send; _responseHoldCount is
        // incremented by the pipeline while that send is in progress and decremented by response disposal.
        // BeginSend vs Dispose (#572): each side writes its own flag with an Interlocked CAS (a full fence)
        // and then reads the other's (BeginSend re-reads _disposeRequested/_isLeased after claiming
        // _sendInProgress; Dispose's TryCompleteLease reads _sendInProgress after setting _disposeRequested),
        // so at least one side sees the other: either the send never starts, or the lease completes in EndSend.
        // _content/_ownsContent are written by the caller's mutators before the send and by the single
        // thread that wins the _isLeased CAS (DisposeContent), and _ownsContent of a redirect hop also between
        // two dispatches (TakeSharedContentFrom); _disposed is used only by standalone requests.
        private UHttpRequestBody _content;
        private bool _ownsContent;
        private int _isLeased;
        private int _disposeRequested;
        private int _responseHoldCount;
        private int _sendInProgress;
        private int _disposed;
        private int _hasManagedTrailerHeader;

        // Test seam (#572): runs inside BeginSend of a client-created request after the disposed and
        // hold-count checks and before _sendInProgress is claimed, so a test can interleave a Dispose there
        // deterministically. Always null outside tests.
        internal Action BeforeSendClaimForTesting;

        // True when the caller chose Timeout (the public constructor's timeout argument or WithTimeout).
        // A standalone request without one takes the sending client's DefaultTimeout (#564). Written
        // by the caller's constructor/mutators before the send, read by the send that copies the request.
        private bool _timeoutExplicit;

        // How often a timeout was set on this request or the requests it was copied from: a TimeoutOverride tells by
        // it whether the timeout it replaces is still the one the request has (#979). Written with Timeout.
        private int _timeoutRevision;

        // Trailer names of the body that this request does not send (#1863), or null. They are kept here because the
        // body, which holds the trailers, may be shared with the requests of the hops before. Written like
        // _hasManagedTrailerHeader: by the constructor and by the caller's mutators before the send.
        private IReadOnlyList<string> _withheldTrailerNames;

        // The one pipeline stage that may change this request in place instead of copying it (#785), see
        // HandOffTo. Null for every request a caller creates. Written and matched on the flow that dispatches the
        // request: HandOffTo is followed at once by the call of that stage, whose first statement takes it.
        // Any other stage that receives the request, also in parallel, only reads a value it does not match.
        private DispatchFunc _handedOffTo;

        /// <summary> Gets the HTTP method for this request. </summary>
        public HttpMethod Method { get; private set; }
        /// <summary> Gets the target URI for this request. </summary>
        public Uri Uri { get; private set; }
        /// <summary> Gets the headers associated with this request. </summary>
        public HttpHeaders Headers => _headers;
        /// <summary> Gets the request body model. </summary>
        /// <remarks>
        /// On <see cref="UHttpResponse.Request"/> the body may be released already; see the remarks there.
        /// </remarks>
        /// <exception cref="ObjectDisposedException">This request was disposed.</exception>
        public UHttpRequestBody Content
        {
            get
            {
                ThrowIfDisposed();
                return _content;
            }
            private set => _content = value ?? new EmptyRequestBody();
        }

        /// <summary> Gets the timeout duration for this request. </summary>
        public TimeSpan Timeout { get; private set; }

        /// <summary>Changes whenever <see cref="Timeout"/> is set; copies that keep the timeout keep it too.</summary>
        internal int TimeoutRevision => _timeoutRevision;

        /// <summary>
        /// The trailer names this request neither announces nor sends, whatever its body declares or its provider
        /// returns (case-insensitive); null when there are none. A redirect to another origin sets them (#1863), and
        /// every copy of the request keeps them. <see cref="WithRequestTrailers"/> clears them.
        /// </summary>
        internal IReadOnlyList<string> WithheldTrailerNames => _withheldTrailerNames;

        /// <summary>
        /// User-provided key-value metadata attached to this request.
        /// </summary>
        public IReadOnlyDictionary<string, object> Metadata => OwnMetadata();

        /// <summary>
        /// The same entries as <see cref="Metadata"/> without giving the request a dictionary of its own (#120). Only
        /// to read at once: it can be the client's shared defaults, so never hand it to user code, write to it or keep
        /// it across a change of the metadata.
        /// </summary>
        internal IReadOnlyDictionary<string, object> MetadataView => Volatile.Read(ref _metadata) ?? _sharedMetadata;

        /// <summary>The dictionary only this request uses, copied from the shared defaults on first need.</summary>
        internal Dictionary<string, object> OwnMetadata()
        {
            var own = Volatile.Read(ref _metadata);
            if (own != null)
                return own;

            var copy = new Dictionary<string, object>(_sharedMetadata);
            return Interlocked.CompareExchange(ref _metadata, copy, null) ?? copy;
        }

        /// <summary>
        /// Optional buffered-body preview for callers that can read the body without copying it from a stream.
        /// </summary>
        public bool TryGetBufferedContent(out ReadOnlyMemory<byte> data)
        {
            ThrowIfDisposed();
            if (_content == null)
            {
                data = ReadOnlyMemory<byte>.Empty;
                return true;
            }

            return _content.TryGetBufferedData(out data);
        }

        /// <summary>True for requests created by a <see cref="UHttpClient"/> (leased, client-bound).</summary>
        internal bool IsClientOwned => _leaseOwner != null;

        /// <summary>True while the lease of a client-created request has not completed.</summary>
        internal bool IsLeaseActive => Volatile.Read(ref _isLeased) != 0;

        internal bool IsOwnedBy(UHttpClient client)
        {
            return ReferenceEquals(_leaseOwner, client);
        }

        // sharedMetadata: the client's defaults (UHttpClient.GetDefaultRequestMetadata), never written here.
        internal UHttpRequest(
            UHttpClient leaseOwner,
            HttpMethod method,
            Uri uri,
            TimeSpan timeout,
            Dictionary<string, object> sharedMetadata)
        {
            _leaseOwner = leaseOwner ?? throw new ArgumentNullException(nameof(leaseOwner));
            Uri = uri ?? throw new ArgumentNullException(nameof(uri));
            Method = method;
            Timeout = timeout;
            _headers = HttpHeaders.CreateRequestFields();
            _sharedMetadata = sharedMetadata ?? throw new ArgumentNullException(nameof(sharedMetadata));
            _content = new EmptyRequestBody();
            _ownsContent = true;
            _isLeased = 1;
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="UHttpRequest"/> class.
        /// </summary>
        /// <param name="method">The HTTP method.</param>
        /// <param name="uri">The target URI.</param>
        /// <param name="headers">Optional headers.</param>
        /// <param name="body">Optional body as a byte array.</param>
        /// <param name="timeout">Optional timeout duration: positive and at most <see cref="int.MaxValue"/>
        /// milliseconds, or <see cref="System.Threading.Timeout.InfiniteTimeSpan"/>. Default 30 seconds.</param>
        /// <param name="metadata">Optional metadata dictionary.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is zero, negative (other
        /// than <see cref="System.Threading.Timeout.InfiniteTimeSpan"/>) or above <see cref="int.MaxValue"/>
        /// milliseconds.</exception>
        public UHttpRequest(
            HttpMethod method,
            Uri uri,
            HttpHeaders headers = null,
            byte[] body = null,
            TimeSpan? timeout = null,
            IReadOnlyDictionary<string, object> metadata = null)
            : this(
                method,
                uri,
                headers,
                body != null ? (UHttpRequestBody)new BufferedRequestBody(body) : new EmptyRequestBody(),
                ownsContent: true,
                timeout.HasValue ? ValidateTimeout(timeout.Value, nameof(timeout)) : (TimeSpan?)null,
                metadata)
        {
            _timeoutExplicit = timeout.HasValue;
        }

        // Copies the headers and the metadata it is given: they stay the caller's. The fields are validated
        // unless they come from another request (#573).
        private UHttpRequest(
            HttpMethod method,
            Uri uri,
            HttpHeaders headers,
            UHttpRequestBody content,
            bool ownsContent,
            TimeSpan? timeout,
            IReadOnlyDictionary<string, object> metadata,
            IReadOnlyList<string> withheldTrailerNames = null)
            : this(
                method,
                uri ?? throw new ArgumentNullException(nameof(uri)),
                HttpHeaders.CreateRequestFields(headers),
                content,
                ownsContent,
                timeout ?? TimeSpan.FromSeconds(30),
                metadata != null
                    ? new Dictionary<string, object>(metadata)
                    : new Dictionary<string, object>(),
                sharedMetadata: null,
                timeoutExplicit: false,
                timeoutRevision: 0,
                withheldTrailerNames)
        {
        }

        // Takes ownership of the headers (a request-field collection) and the metadata dictionary without
        // copying them (#569): the caller passes fresh copies and keeps no reference to either. Without an
        // ownedMetadata the request starts with the client defaults in sharedMetadata.
        private UHttpRequest(
            HttpMethod method,
            Uri uri,
            HttpHeaders ownedHeaders,
            UHttpRequestBody content,
            bool ownsContent,
            TimeSpan timeout,
            Dictionary<string, object> ownedMetadata,
            Dictionary<string, object> sharedMetadata,
            bool timeoutExplicit,
            int timeoutRevision,
            IReadOnlyList<string> withheldTrailerNames)
        {
            Method = method;
            Uri = uri;
            _headers = ownedHeaders;
            _content = content ?? new EmptyRequestBody();
            _ownsContent = ownsContent;
            Timeout = timeout;
            _metadata = ownedMetadata;
            _sharedMetadata = ownedMetadata == null ? sharedMetadata : null;
            _timeoutExplicit = timeoutExplicit;
            _timeoutRevision = timeoutRevision;
            _withheldTrailerNames = withheldTrailerNames;
            _hasManagedTrailerHeader = _content != null && _content.TrailerProvider != null ? 1 : 0;
            if (_hasManagedTrailerHeader != 0)
                SyncManagedTrailerHeader();
        }

        /// <summary>
        /// Creates a detached copy of this request.
        /// </summary>
        public UHttpRequest Clone()
        {
            ThrowIfDisposed();
            var ownMetadata = Volatile.Read(ref _metadata);
            return new UHttpRequest(
                Method,
                Uri,
                HttpHeaders.CreateRequestFields(_headers),
                Content.CloneDetached(),
                ownsContent: true,
                Timeout,
                ownMetadata != null ? new Dictionary<string, object>(ownMetadata) : null,
                _sharedMetadata,
                _timeoutExplicit,
                _timeoutRevision,
                _withheldTrailerNames);
        }

        /// <summary>
        /// Creates a copy to pass to the next pipeline stage: its own headers and metadata, the same method, URI
        /// and timeout, and the same body object. The body still belongs to this request.
        /// </summary>
        /// <remarks>
        /// <para>For interceptors: send the copy with <see cref="RequestContext.DispatchDerivedAsync"/>. A copy
        /// that will be sent as a request of its own is made with <see cref="Clone"/>.</para>
        /// <para>Lifetime: the copy is valid only while this request is. Use it inside the dispatch that received
        /// this request and do not store it. It holds nothing that needs disposing until it gets a body of its own
        /// (<see cref="WithBody(byte[])"/>, <see cref="WithLeasedBody(IMemoryOwner{byte}, int)"/> and the other
        /// body methods); it owns that one, and disposing the copy releases it.</para>
        /// <para>Attempts: derive a new request for every attempt, and send a body again only when its
        /// <see cref="UHttpRequestBody.Replayability"/> is not
        /// <see cref="RequestBodyReplayability.NonReplayable"/>. Requests that share a body are sent one after
        /// another, never in parallel: a body allows one read at a time.</para>
        /// <para>Do not pass the copy to <see cref="UHttpClient.SendBufferedAsync"/> or
        /// <see cref="UHttpClient.SendStreamingAsync"/>: a client treats it as a standalone request and replaces a
        /// timeout the caller did not choose with its <see cref="UHttpClientOptions.DefaultTimeout"/>.</para>
        /// <para>Do not call <see cref="WithRequestTrailers"/> on a copy that still shares its body: trailers are
        /// stored on the body, so this request would send them too.</para>
        /// </remarks>
        /// <exception cref="ObjectDisposedException">This request was disposed.</exception>
        public UHttpRequest CreateDerived()
        {
            ThrowIfDisposed();
            return CreateDerivedCore(Timeout, _timeoutRevision);
        }

        /// <summary>
        /// Like <see cref="CreateDerived()"/>, with another timeout. The timeout is not marked as chosen by the
        /// caller (<see cref="RequestMetadataKeys.ExplicitTimeout"/> keeps the value it has on this request).
        /// </summary>
        /// <remarks>The lifetime and body rules of <see cref="CreateDerived()"/> apply.</remarks>
        /// <param name="timeout">Same range as <see cref="WithTimeout"/>.</param>
        /// <exception cref="ArgumentOutOfRangeException">The timeout is out of range.</exception>
        /// <exception cref="ObjectDisposedException">This request was disposed.</exception>
        public UHttpRequest CreateDerived(TimeSpan timeout)
        {
            ThrowIfDisposed();
            return CreateDerivedCore(ValidateTimeout(timeout, nameof(timeout)), _timeoutRevision + 1);
        }

        /// <summary>
        /// Adds or replaces a header on this request. Note: Mutates the request in-place.
        /// </summary>
        /// <remarks>
        /// A <c>Host</c> header replaces the authority taken from <see cref="Uri"/> on both protocols, for
        /// example to reach a virtual host on an IP address: HTTP/1.1 sends it as the Host field and HTTP/2 as
        /// the <c>:authority</c> pseudo-header (RFC 9113 Section 8.3.1), never as a <c>host</c> field. On
        /// HTTP/2 the value must be <c>uri-host [":" port]</c> (RFC 3986 authority characters, no userinfo),
        /// otherwise the request fails with <see cref="UHttpErrorType.InvalidRequest"/>. An HTTP/1.1 request
        /// sent to a forward proxy in absolute form keeps the URI authority. The connection, TLS server name
        /// and certificate check still follow <see cref="Uri"/>.
        /// </remarks>
        public UHttpRequest WithHeader(string name, string value)
        {
            ThrowIfDisposed();
            // Request headers validate name and value (RFC 9110 Sections 5.1 and 5.5, #573).
            _headers.Set(name, value);
            if (Volatile.Read(ref _hasManagedTrailerHeader) != 0 &&
                string.Equals(name, "Trailer", StringComparison.OrdinalIgnoreCase))
            {
                SyncManagedTrailerHeader();
            }
            return this;
        }

        /// <summary>
        /// Replaces all headers on this request with the provided set. Note: Mutates the request in-place.
        /// </summary>
        public UHttpRequest WithHeaders(HttpHeaders newHeaders)
        {
            ThrowIfDisposed();
            if (ReferenceEquals(newHeaders, _headers))
                return this;

            // Validates every field before clearing, so an invalid set leaves the headers unchanged.
            _headers.ReplaceWithRequestFields(newHeaders);
            SyncManagedTrailerHeader();
            return this;
        }

        /// <summary>
        /// Adds every field of <paramref name="headers"/> to this request without removing any header it
        /// already has: each value is appended as <see cref="HttpHeaders.Add"/> does, so a name present on
        /// both ends up with the existing values followed by the new ones. Use
        /// <see cref="WithHeader"/> to replace a single-valued field such as <c>Content-Type</c>, and
        /// <see cref="WithHeaders"/> to replace the whole set. Every field is validated before any is added,
        /// so an invalid field throws and leaves the headers unchanged. Passing this request's own
        /// <see cref="Headers"/> changes nothing. Note: Mutates the request in-place.
        /// </summary>
        /// <param name="headers">The fields to add; not modified.</param>
        /// <returns>This request.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="headers"/> is null.</exception>
        /// <exception cref="ArgumentException">A field name is not an RFC 9110 token, or a value is not a
        /// valid field value (as for <see cref="WithHeader"/>).</exception>
        /// <exception cref="ObjectDisposedException">The request was disposed.</exception>
        public UHttpRequest AddHeaders(HttpHeaders headers)
        {
            ThrowIfDisposed();
            if (headers == null)
                throw new ArgumentNullException(nameof(headers));
            if (ReferenceEquals(headers, _headers))
                return this;

            _headers.AddRequestFields(headers);
            SyncManagedTrailerHeader();
            return this;
        }

        /// <summary>
        /// Sets or replaces the request body using a byte array. Note: Mutates the request in-place.
        /// </summary>
        public UHttpRequest WithBody(byte[] body)
        {
            return WithBody(body != null
                ? new ReadOnlyMemory<byte>(body)
                : ReadOnlyMemory<byte>.Empty);
        }

        /// <summary>
        /// Sets or replaces the request body using raw bytes. Note: Mutates the request in-place.
        /// </summary>
        public UHttpRequest WithBody(ReadOnlyMemory<byte> body)
        {
            ThrowIfDisposed();
            ReplaceContent(
                body.IsEmpty
                    ? (UHttpRequestBody)new EmptyRequestBody()
                    : new BufferedRequestBody(body),
                ownsContent: true);
            return this;
        }

        /// <summary>
        /// Sets or replaces the request body using a UTF-8 string. Note: Mutates the request in-place.
        /// </summary>
        public UHttpRequest WithBody(string body)
        {
            ThrowIfDisposed();
            ReplaceContent(
                body != null
                    ? (UHttpRequestBody)new BufferedRequestBody(Encoding.UTF8.GetBytes(body))
                    : new EmptyRequestBody(),
                ownsContent: true);
            return this;
        }

        /// <summary>
        /// Sets or replaces the request body using a pooled memory owner. Note: Mutates the request in-place.
        /// </summary>
        public UHttpRequest WithLeasedBody(IMemoryOwner<byte> bodyOwner, int length)
        {
            ThrowIfDisposed();
            ReplaceContent(
                bodyOwner != null
                    ? (UHttpRequestBody)new OwnedMemoryRequestBody(bodyOwner, length)
                    : new EmptyRequestBody(),
                ownsContent: true);
            return this;
        }

        /// <summary>
        /// Sets or replaces the request body using a stream. Note: Mutates the request in-place.
        /// </summary>
        public UHttpRequest WithStreamBody(Stream stream, long? contentLength = null, bool leaveOpen = false)
        {
            ThrowIfDisposed();
            ReplaceContent(
                stream != null
                    ? (UHttpRequestBody)new StreamRequestBody(stream, contentLength, leaveOpen)
                    : new EmptyRequestBody(),
                ownsContent: true);
            return this;
        }

        /// <summary>
        /// Sets or replaces the request body using a replayable stream factory. Note: Mutates the request in-place.
        /// </summary>
        public UHttpRequest WithBodyFactory(
            Func<CancellationToken, ValueTask<Stream>> factory,
            long? contentLength = null)
        {
            ThrowIfDisposed();
            ReplaceContent(
                factory != null
                    ? (UHttpRequestBody)new FactoryRequestBody(factory, contentLength)
                    : new EmptyRequestBody(),
                ownsContent: true);
            return this;
        }

        /// <summary>
        /// Declares request trailers and attaches a provider that will produce them after the body reaches EOF.
        /// The declared names are mirrored into the Trailer request header for transport serialization.
        /// HTTP/1.1 sends request trailers only on chunked bodies; zero-length bodies with request trailers
        /// are emitted as chunked requests so the terminal trailer block can still be written.
        /// </summary>
        /// <remarks>
        /// The trailers are stored on the body. On a request made with <see cref="CreateDerived()"/> that still
        /// shares its body, this also changes the original request: give the derived request a body of its own first.
        /// </remarks>
        public UHttpRequest WithRequestTrailers(
            IReadOnlyList<string> declaredNames,
            Func<HttpHeaders> provider)
        {
            ThrowIfDisposed();
            if (declaredNames == null)
                throw new ArgumentNullException(nameof(declaredNames));
            if (provider == null)
                throw new ArgumentNullException(nameof(provider));

            ValidateDeclaredTrailerNames(declaredNames);

            Content.SetRequestTrailers(declaredNames, provider);
            // Trailers set on a redirect hop are meant for that hop, like a header set on it.
            _withheldTrailerNames = null;
            Interlocked.Exchange(ref _hasManagedTrailerHeader, 1);
            SyncManagedTrailerHeader();
            return this;
        }

        /// <summary>
        /// Sets or clears the Expect: 100-continue header on this request.
        /// The transport-specific wait semantics are applied only when the request
        /// ultimately carries a body.
        /// </summary>
        public UHttpRequest WithExpectContinue(bool enable = true)
        {
            ThrowIfDisposed();

            if (enable)
                _headers.Set("Expect", "100-continue");
            else
                _headers.Remove("Expect");

            return this;
        }

        /// <summary>
        /// Sets the timeout for this request. Note: Mutates the request in-place.
        /// </summary>
        /// <param name="timeout">Positive and at most <see cref="int.MaxValue"/> milliseconds, or
        /// <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> for no timeout.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is zero, negative (other
        /// than <see cref="System.Threading.Timeout.InfiniteTimeSpan"/>) or above <see cref="int.MaxValue"/>
        /// milliseconds (for example <see cref="TimeSpan.MaxValue"/>).</exception>
        public UHttpRequest WithTimeout(TimeSpan timeout)
        {
            ThrowIfDisposed();
            Timeout = ValidateTimeout(timeout, nameof(timeout));
            _timeoutRevision++;
            _timeoutExplicit = true;
            OwnMetadata()[RequestMetadataKeys.ExplicitTimeout] = true;
            return this;
        }

        /// <summary>
        /// Adds or replaces a metadata key-value pair on this request. Note: Mutates the request in-place.
        /// </summary>
        public UHttpRequest WithMetadata(string key, object value)
        {
            ThrowIfDisposed();
            if (key == null)
                throw new ArgumentNullException(nameof(key));

            OwnMetadata()[key] = value;
            return this;
        }

        /// <summary>
        /// Replaces all metadata on this request with the provided dictionary. Note: Mutates the request in-place.
        /// For a request created by a <see cref="UHttpClient"/>, the client's policy keys
        /// (<see cref="RequestMetadataKeys.FollowRedirects"/>, <see cref="RequestMetadataKeys.MaxRedirects"/>,
        /// <see cref="RequestMetadataKeys.AllowCleartext"/> and the resolved proxy) that
        /// <paramref name="metadata"/> does not set are restored from the client options afterwards, so
        /// replacing the metadata never drops the client policy. Values in <paramref name="metadata"/> win.
        /// </summary>
        public UHttpRequest WithMetadata(IReadOnlyDictionary<string, object> metadata)
        {
            ThrowIfDisposed();
            var own = OwnMetadata();
            if (ReferenceEquals(metadata, own))
                return this;

            own.Clear();
            if (metadata != null)
            {
                foreach (var pair in metadata)
                    own[pair.Key] = pair.Value;
            }

            // #564: the clear above would otherwise send the request with no cleartext, proxy or
            // redirect policy (the transport's own defaults).
            _leaseOwner?.ApplyDefaultMetadata(this);
            return this;
        }

        /// <summary>
        /// Sends this request through the owning client.
        /// Only available for requests created by <see cref="UHttpClient"/>.
        /// </summary>
        public async ValueTask<UHttpResponse> SendBufferedAsync(CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            if (_leaseOwner == null)
                throw new InvalidOperationException(
                    "This request is not associated with a client. Use client.SendBufferedAsync(request) instead.");

            try
            {
                return await _leaseOwner.SendBufferedAsync(this, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Dispose();
            }
        }

        /// <summary>Sends this request through the client that created it and returns the response with a streaming body. The request is disposed afterwards.</summary>
        /// <remarks>
        /// The caller owns the returned response and must dispose it: disposing a response whose body has
        /// not been read to the end discards the rest of the body: the transport may drain a small remainder in
        /// the background to keep the connection for reuse, otherwise it aborts the transfer (see
        /// <see cref="UHttpStreamingResponse.Dispose"/>). Trailers become
        /// available through <see cref="UHttpStreamingResponse.GetTrailersAsync"/> once the body has been
        /// consumed.
        /// </remarks>
        /// <exception cref="InvalidOperationException">The request is not associated with a client.</exception>
        public async ValueTask<UHttpStreamingResponse> SendStreamingAsync(CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            if (_leaseOwner == null)
                throw new InvalidOperationException(
                    "This request is not associated with a client. Use client.SendStreamingAsync(request) instead.");

            try
            {
                return await _leaseOwner.SendStreamingAsync(this, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Dispose();
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Prints the method, scheme, host, port and path only: userinfo, the query and the fragment
        /// are left out because they can carry credentials and API keys, and request text ends up in
        /// logs and crash reports (RFC 9110 Section 4.2.4, #571).
        /// </remarks>
        public override string ToString()
        {
            return $"{Method} {FormatUriForDisplay(Uri)}";
        }

        private static string FormatUriForDisplay(Uri uri)
        {
            if (uri == null)
                return string.Empty;

            if (uri.IsAbsoluteUri)
                return uri.Scheme + "://" + uri.Authority + uri.AbsolutePath;

            // A relative reference: drop the query and fragment, and the userinfo of a
            // network-path reference ("//user:pass@host/path").
            var text = uri.OriginalString;
            int end = text.IndexOfAny(QueryOrFragmentStart);
            if (end >= 0)
                text = text.Substring(0, end);

            if (text.StartsWith("//", StringComparison.Ordinal))
            {
                int authorityEnd = text.IndexOf('/', 2);
                if (authorityEnd < 0)
                    authorityEnd = text.Length;

                int at = text.LastIndexOf('@', authorityEnd - 1, authorityEnd - 2);
                if (at >= 0)
                    text = "//" + text.Substring(at + 1);
            }

            return text;
        }

        private static readonly char[] QueryOrFragmentStart = { '?', '#' };

        /// <summary>
        /// Releases the request. For a client-created request this ends the lease: owned body content is
        /// disposed once the in-flight send (if any) has finished and every response referencing the request
        /// has been disposed. For any request, the content is also kept until the send has finished internally.
        /// A streaming send returns its response before that, over HTTP/1.1 and HTTP/2 and even when the whole
        /// body was sent, so a stream or a leased buffer may be released shortly after this call, on another
        /// thread. Calling it more than once is a no-op.
        /// </summary>
        public void Dispose()
        {
            if (_leaseOwner == null)
            {
                if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
                    return;

                DisposeContent();
                return;
            }

            if (Interlocked.CompareExchange(ref _disposeRequested, 1, 0) != 0)
                return;

            TryCompleteLease();
        }

        internal void ApplyDefaultHeaders(HttpHeaders defaultHeaders)
        {
            CopyHeaders(defaultHeaders, _headers);
        }

        /// <summary>
        /// #564: the copy a <see cref="UHttpClient"/> sends for a request it did not create. It shares
        /// the content (not owned, so the caller's request keeps owning and disposing it) and copies
        /// headers and metadata, so the client policy merged into it never mutates the caller's
        /// request: the same request sent through another client gets that client's policy. Default
        /// headers are added only for names the request does not set; the timeout is
        /// <paramref name="defaultTimeout"/> unless the caller chose one.
        /// </summary>
        internal UHttpRequest CreateClientPolicyCopy(TimeSpan defaultTimeout, HttpHeaders defaultHeaders)
        {
            ThrowIfDisposed();

            var copy = new UHttpRequest(
                Method,
                Uri,
                _headers,
                Content,
                ownsContent: false,
                _timeoutExplicit ? Timeout : defaultTimeout,
                MetadataView,
                _withheldTrailerNames)
            {
                _timeoutExplicit = _timeoutExplicit
            };

            if (defaultHeaders != null)
            {
                foreach (var field in defaultHeaders.Fields)
                {
                    var name = field.Name;
                    if (copy._headers.Contains(name))
                        continue;

                    var values = field.Values;
                    copy._headers.Set(name, values[0]);
                    for (int i = 1; i < values.Count; i++)
                        copy._headers.Add(name, values[i]);
                }
            }

            return copy;
        }

        internal void BeginSend()
        {
            ThrowIfDisposed();
            if (_leaseOwner == null)
                return;

            if (Volatile.Read(ref _responseHoldCount) != 0)
            {
                throw new InvalidOperationException(
                    "Cannot send a client-created request while a previous response still references it.");
            }

            BeforeSendClaimForTesting?.Invoke();

            if (Interlocked.CompareExchange(ref _sendInProgress, 1, 0) != 0)
            {
                throw new InvalidOperationException("Request is already being sent.");
            }

            // A Dispose that ran after ThrowIfDisposed may have read _sendInProgress == 0 and completed the
            // lease (content disposed), or may have seen this claim and left the completion to EndSend.
            // Either way the send must not start: release the claim, complete the lease and fail (#572).
            if (Volatile.Read(ref _disposeRequested) != 0 || Volatile.Read(ref _isLeased) == 0)
            {
                Interlocked.Exchange(ref _sendInProgress, 0);
                TryCompleteLease();
                throw new ObjectDisposedException(nameof(UHttpRequest));
            }
        }

        internal void EndSend()
        {
            if (_leaseOwner == null)
                return;

            Interlocked.Exchange(ref _sendInProgress, 0);
            TryCompleteLease();
        }

        /// <summary>
        /// Takes a dispatch hold on the body this request sends (<see cref="UHttpRequestBody.TryHoldForDispatch"/>)
        /// and returns the body, or null when the content is released already. The hold is on the body, not
        /// on this request, because copies of a request share its body and only one of them owns it (#1686).
        /// </summary>
        internal UHttpRequestBody HoldContentForDispatch()
        {
            var content = _content;
            return content != null && content.TryHoldForDispatch() ? content : null;
        }

        internal void RetainForResponse()
        {
            if (_leaseOwner == null)
                return;

            Interlocked.Increment(ref _responseHoldCount);
        }

        internal void ReleaseResponseHold()
        {
            if (_leaseOwner == null)
                return;

            // An unmatched release (a double release by a caller bug) is clamped: the count is only
            // decremented while positive, so it is never observed below zero (a transient negative value made
            // a concurrent EndSend/Dispose skip completion and the old early return then skipped it too,
            // leaking the lease, #148). Completion is always attempted afterwards; TryCompleteLease is
            // idempotent (CAS on _isLeased), so the lease still completes exactly once.
            int current;
            do
            {
                current = Volatile.Read(ref _responseHoldCount);
                if (current <= 0)
                    break;
            }
            while (Interlocked.CompareExchange(ref _responseHoldCount, current - 1, current) != current);

            TryCompleteLease();
        }

        /// <summary>
        /// The request timeout rule of the public entry points (#570): positive and at most
        /// <see cref="int.MaxValue"/> milliseconds (the timer range of CancelAfter), or
        /// <see cref="System.Threading.Timeout.InfiniteTimeSpan"/>. Anything else throws
        /// <see cref="ArgumentOutOfRangeException"/> naming <paramref name="paramName"/>, so a bad value
        /// fails where it is set instead of failing every send.
        /// </summary>
        internal static TimeSpan ValidateTimeout(TimeSpan timeout, string paramName)
        {
            if (timeout == System.Threading.Timeout.InfiniteTimeSpan)
                return timeout;
            if (timeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(paramName, "Must be positive or Timeout.InfiniteTimeSpan.");
            if (timeout.TotalMilliseconds > int.MaxValue)
            {
                throw new ArgumentOutOfRangeException(paramName,
                    "Must be less than or equal to Int32.MaxValue milliseconds, or Timeout.InfiniteTimeSpan.");
            }

            return timeout;
        }

        internal void SetTimeoutInternal(TimeSpan timeout)
        {
            ThrowIfDisposed();
            Timeout = timeout;
            _timeoutRevision++;
        }

        internal UHttpRequest WithLeasedBody(IMemoryOwner<byte> bodyOwner)
        {
            return WithLeasedBody(bodyOwner, bodyOwner?.Memory.Length ?? 0);
        }

        internal UHttpRequest WithContentInternal(UHttpRequestBody content)
        {
            ThrowIfDisposed();
            ReplaceContent(content, ownsContent: true);
            return this;
        }

        /// <summary>
        /// Gives this request to the stage behind <paramref name="next"/>, which may then change it in place (#785).
        /// Only for the interceptor that made this copy, or that took it with <see cref="TryTakeHandOff"/>, directly
        /// before it calls <paramref name="next"/>, and only when it does not read or send the request again.
        /// </summary>
        /// <remarks>
        /// The hand-off names one dispatch function, not "the next first-party interceptor": when a third-party
        /// interceptor sits in between, <paramref name="next"/> is its function. It ignores the hand-off, may keep
        /// or resend the request, and the stage after it does not match and makes its own copy.
        /// </remarks>
        internal void HandOffTo(DispatchFunc next)
        {
            _handedOffTo = next;
        }

        /// <summary>
        /// True when this request was handed to <paramref name="self"/>, the dispatch function the calling
        /// interceptor returned from <see cref="IHttpInterceptor.Wrap"/>: nobody else changes or resends the
        /// request, so the interceptor may change it in place. True once per <see cref="HandOffTo"/>.
        /// </summary>
        internal bool TryTakeHandOff(DispatchFunc self)
        {
            if (self == null || !ReferenceEquals(_handedOffTo, self))
                return false;

            _handedOffTo = null;
            return true;
        }

        private UHttpRequest CreateDerivedCore(TimeSpan timeout, int timeoutRevision)
        {
            var ownMetadata = Volatile.Read(ref _metadata);
            return new UHttpRequest(
                Method,
                Uri,
                HttpHeaders.CreateRequestFields(_headers),
                Content,
                ownsContent: false,
                timeout,
                ownMetadata != null ? new Dictionary<string, object>(ownMetadata) : null,
                _sharedMetadata,
                _timeoutExplicit,
                timeoutRevision,
                _withheldTrailerNames);
        }

        internal static UHttpRequest CreateDerived(
            HttpMethod method,
            Uri uri,
            HttpHeaders headers,
            UHttpRequestBody content,
            bool ownsContent,
            TimeSpan timeout,
            IReadOnlyDictionary<string, object> metadata)
        {
            return new UHttpRequest(
                method,
                uri,
                headers,
                content,
                ownsContent,
                timeout,
                metadata);
        }

        /// <summary>
        /// The request that follows this one in a redirect chain (#805). It takes <paramref name="ownedHeaders"/>
        /// and <paramref name="ownedMetadata"/> without copying them: pass fresh copies and keep no reference to
        /// either. With <paramref name="shareContent"/> it sends the body of this request, which stays its owner
        /// (<see cref="TakeSharedContentFrom"/>); without, it has no body. The follow-up sends none of the trailers in
        /// <paramref name="withheldTrailerNames"/> (<see cref="WithheldTrailerNames"/>); the shared body does not change.
        /// </summary>
        internal UHttpRequest CreateFollowUp(
            HttpMethod method,
            Uri uri,
            HttpHeaders ownedHeaders,
            Dictionary<string, object> ownedMetadata,
            bool shareContent,
            IReadOnlyList<string> withheldTrailerNames)
        {
            if (uri == null)
                throw new ArgumentNullException(nameof(uri));

            return new UHttpRequest(
                method,
                uri,
                ownedHeaders,
                shareContent ? Content : new EmptyRequestBody(),
                ownsContent: !shareContent,
                Timeout,
                ownedMetadata,
                sharedMetadata: null,
                timeoutExplicit: false,
                _timeoutRevision,
                withheldTrailerNames);
        }

        /// <summary>
        /// Moves the ownership of a body this request shares with <paramref name="source"/> here, when
        /// <paramref name="source"/> owns it: <paramref name="source"/> can then be disposed and the body stays
        /// usable. Call it only while neither request is being dispatched.
        /// </summary>
        internal void TakeSharedContentFrom(UHttpRequest source)
        {
            if (!source._ownsContent || !ReferenceEquals(_content, source._content))
                return;

            source._ownsContent = false;
            _ownsContent = true;
        }

        /// <summary>
        /// Disposes the body this request owns and leaves the request itself usable: <see cref="Content"/> keeps
        /// returning that body (#1763). A body shared with another request is not touched. Call it once the
        /// dispatch of this request has returned.
        /// </summary>
        /// <remarks>
        /// Writes no field, because the caller may hold this request already (<see cref="UHttpResponse.Request"/>)
        /// and read or dispose it on another thread; disposing the body twice is a no-op.
        /// </remarks>
        internal void ReleaseOwnedContent()
        {
            if (_ownsContent)
                _content?.Dispose();
        }

        private void TryCompleteLease()
        {
            if (_leaseOwner == null)
                return;
            if (Volatile.Read(ref _disposeRequested) == 0)
                return;
            if (Volatile.Read(ref _sendInProgress) != 0)
                return;
            if (Volatile.Read(ref _responseHoldCount) != 0)
                return;
            if (Interlocked.CompareExchange(ref _isLeased, 0, 1) != 1)
                return;

            // The lease is one-shot: the request object is never handed out again, so nothing is reset.
            DisposeContent();
        }

        // Internal so body-building modules (JSON, Files) can reject a disposed request before they
        // rent a pooled buffer for it (#1035).
        internal void ThrowIfDisposed()
        {
            if (_leaseOwner == null)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    throw new ObjectDisposedException(nameof(UHttpRequest));
                return;
            }

            if (Volatile.Read(ref _isLeased) == 0 || Volatile.Read(ref _disposeRequested) != 0)
                throw new ObjectDisposedException(nameof(UHttpRequest));
        }

        private static void ValidateHeaderInput(string value, string paramName)
        {
            if (value != null && (value.IndexOf('\r') >= 0 || value.IndexOf('\n') >= 0))
                throw new ArgumentException(
                    $"Header {paramName} must not contain CR or LF characters.",
                    paramName);
        }

        private static void CopyHeaders(HttpHeaders source, HttpHeaders destination)
        {
            // Copying a collection onto itself changes nothing, and Fields may not be walked while it changes.
            if (source == null || destination == null || ReferenceEquals(source, destination))
                return;

            foreach (var field in source.Fields)
            {
                var name = field.Name;
                var values = field.Values;
                destination.Set(name, values[0]);
                for (int i = 1; i < values.Count; i++)
                    destination.Add(name, values[i]);
            }
        }

        private void ReplaceContent(UHttpRequestBody content, bool ownsContent)
        {
            var nextContent = content ?? new EmptyRequestBody();
            var previousContent = _content;
            var previousOwned = _ownsContent;

            _content = nextContent;
            _ownsContent = ownsContent;
            if (nextContent.TrailerProvider != null)
                Interlocked.Exchange(ref _hasManagedTrailerHeader, 1);

            SyncManagedTrailerHeader();

            if (previousOwned && previousContent != null && !ReferenceEquals(previousContent, nextContent))
                previousContent.Dispose();
        }

        private void SyncManagedTrailerHeader()
        {
            if (Volatile.Read(ref _hasManagedTrailerHeader) == 0)
                return;

            if (_content == null || _content.TrailerProvider == null)
            {
                _headers.Remove("Trailer");
                Interlocked.Exchange(ref _hasManagedTrailerHeader, 0);
                return;
            }

            var value = BuildDeclaredTrailerHeaderValue(_content.DeclaredTrailerNames, _withheldTrailerNames);
            if (value == null)
            {
                _headers.Remove("Trailer");
                return;
            }

            _headers.Set("Trailer", value);
        }

        private static void ValidateDeclaredTrailerNames(IReadOnlyList<string> declaredNames)
        {
            // Core validates syntax and duplicate declarations only.
            // Transport-specific prohibited trailer fields are filtered later because Core must
            // remain independent from the transport assembly.
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < declaredNames.Count; i++)
            {
                var name = declaredNames[i];
                ValidateHeaderInput(name, nameof(declaredNames));
                ValidateTrailerFieldName(name);
                if (!seenNames.Add(name))
                {
                    throw new ArgumentException(
                        $"Duplicate trailer field name declared: {name}",
                        nameof(declaredNames));
                }
            }
        }

        // Null when no name remains.
        private static string BuildDeclaredTrailerHeaderValue(
            IReadOnlyList<string> declaredNames,
            IReadOnlyList<string> withheldNames)
        {
            if (declaredNames == null)
                return null;

            string single = null;
            StringBuilder builder = null;
            for (int i = 0; i < declaredNames.Count; i++)
            {
                var name = declaredNames[i];
                if (SensitiveHeaders.IsListed(withheldNames, name))
                    continue;

                if (single == null)
                {
                    single = name;
                    continue;
                }

                builder ??= new StringBuilder(single);
                builder.Append(", ").Append(name);
            }

            return builder?.ToString() ?? single;
        }

        private static void ValidateTrailerFieldName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("Trailer field name cannot be null or empty.", nameof(name));

            var span = name.AsSpan();
            for (int i = 0; i < span.Length; i++)
            {
                if (!HttpFieldSyntax.IsTokenChar(span[i]))
                    throw new ArgumentException(
                        $"Trailer field name contains invalid characters: {name}",
                        nameof(name));
            }
        }

        private void DisposeContent()
        {
            if (!_ownsContent || _content == null)
                return;

            var content = _content;
            _content = null;
            _ownsContent = false;
            content.Dispose();
        }
    }
}
