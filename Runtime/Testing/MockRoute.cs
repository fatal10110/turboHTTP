using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;

namespace TurboHTTP.Testing
{
    public sealed class MockRoute
    {
        public HttpMethod Method { get; set; }
        public string PathPattern { get; set; }
        public Func<MockRequestContext, ValueTask<MockResponse>> Handler { get; set; }
        public int? RemainingInvocations { get; internal set; }
        public int Priority { get; set; }

        internal string RouteId { get; set; }
        internal long RegistrationOrder { get; set; }

        // Copied from the builder when the route is published; never mutated afterwards, so the server
        // evaluates matchers outside its lock (#1070).
        internal Func<MockRequestContext, bool>[] Matchers { get; set; } = Array.Empty<Func<MockRequestContext, bool>>();

        // Guarded by the owning MockHttpServer's lock: false once the route was removed, cleared or
        // replaced by a later builder call, so a match evaluated on an older snapshot is not used.
        internal bool IsPublished { get; set; }
    }

    public sealed class MockResponse
    {
        public int StatusCode { get; set; } = 200;
        public HttpHeaders Headers { get; set; } = new HttpHeaders();
        public byte[] Body { get; set; }
        public TimeSpan Delay { get; set; } = TimeSpan.Zero;
    }

    public sealed class MockRequestContext
    {
        // Bytes MockHttpServer read from a stream, factory or file body (#1241); null for a buffered body.
        private readonly byte[] _readBody;

        public MockRequestContext(UHttpRequest request, RequestContext pipelineContext, CancellationToken cancellationToken)
        {
            Request = request ?? throw new ArgumentNullException(nameof(request));
            PipelineContext = pipelineContext ?? throw new ArgumentNullException(nameof(pipelineContext));
            CancellationToken = cancellationToken;
        }

        internal MockRequestContext(
            UHttpRequest request,
            RequestContext pipelineContext,
            CancellationToken cancellationToken,
            byte[] readBody,
            bool bodyTruncated)
            : this(request, pipelineContext, cancellationToken)
        {
            _readBody = readBody;
            IsBodyTruncated = bodyTruncated;
        }

        public UHttpRequest Request { get; }
        public RequestContext PipelineContext { get; }
        public CancellationToken CancellationToken { get; }

        public string Path => Request.Uri.AbsolutePath;
        public string Query => Request.Uri.Query;
        public HttpHeaders Headers => Request.Headers;

        /// <summary>
        /// The request body: a buffered body as sent, or the bytes <see cref="MockHttpServer"/> read from a
        /// stream, factory or file body (at most <see cref="MockHttpServer.MaxRequestBodyBytes"/>, see
        /// <see cref="IsBodyTruncated"/>). Empty when the body could not be read.
        /// </summary>
        public ReadOnlyMemory<byte> Body => TryGetBufferedBody(out var body)
            ? body
            : ReadOnlyMemory<byte>.Empty;

        /// <summary>
        /// True when the request body was longer than <see cref="MockHttpServer.MaxRequestBodyBytes"/>:
        /// <see cref="Body"/> then holds only its first bytes.
        /// </summary>
        public bool IsBodyTruncated { get; }

        /// <summary>
        /// Gets the request body bytes: a buffered body, or the bytes <see cref="MockHttpServer"/> read from a
        /// stream, factory or file body before matching. False when the body could not be read.
        /// </summary>
        public bool TryGetBufferedBody(out ReadOnlyMemory<byte> body)
        {
            if (Request.TryGetBufferedContent(out body))
                return true;

            if (_readBody != null)
            {
                body = _readBody;
                return true;
            }

            body = ReadOnlyMemory<byte>.Empty;
            return false;
        }
    }

    public sealed class MockHistoryEntry
    {
        public DateTime TimestampUtc { get; set; }
        public HttpMethod Method { get; set; }
        public string Path { get; set; }
        public HttpHeaders RequestHeaders { get; set; }
        public byte[] RequestBody { get; set; }
        public string RouteId { get; set; }
        public int ResponseStatusCode { get; set; }
        public TimeSpan Duration { get; set; }
    }
}
