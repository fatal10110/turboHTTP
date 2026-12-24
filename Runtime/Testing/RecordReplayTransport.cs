#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Testing
{
    /// <summary>What a <see cref="RecordReplayTransport"/> does with each request.</summary>
    public enum RecordReplayMode
    {
        /// <summary>
        /// Sends every request through the inner transport and records the redacted exchange in memory;
        /// <see cref="RecordReplayTransport.SaveRecordings"/> (or dispose, with
        /// <see cref="RecordReplayTransportOptions.AutoFlushOnDispose"/>) writes it to
        /// <see cref="RecordReplayTransportOptions.RecordingPath"/>. Needs an inner transport.
        /// </summary>
        Record,

        /// <summary>
        /// Answers requests from the recording at <see cref="RecordReplayTransportOptions.RecordingPath"/>
        /// (loaded when the transport is constructed); each recorded entry is used once. A request with no
        /// matching entry is handled by <see cref="RecordReplayTransportOptions.MismatchPolicy"/>. The inner
        /// transport is optional and is used only as the Warn/Relaxed fallback.
        /// </summary>
        Replay,

        /// <summary>Sends every request through the inner transport and records nothing (the default).</summary>
        Passthrough
    }

    /// <summary>What Replay mode does with a request that matches no recorded entry by its request key.</summary>
    public enum RecordReplayMismatchPolicy
    {
        /// <summary>The request fails with a <see cref="UHttpException"/> naming the unmatched key (the default).</summary>
        Strict,

        /// <summary>
        /// The mismatch is logged through <see cref="RecordReplayTransportOptions.Logger"/> and the request is sent
        /// through the inner transport. Without an inner transport the request fails as under
        /// <see cref="Strict"/>, and the mismatch is still logged.
        /// </summary>
        Warn,

        /// <summary>
        /// A request that misses the strict key may use an entry recorded for the same method and redacted URL
        /// (headers and body ignored); that match is logged. Otherwise the request goes to the inner transport,
        /// as under <see cref="Warn"/>, or, without one, fails as under <see cref="Strict"/> after a log line.
        /// </summary>
        Relaxed
    }

    /// <summary>
    /// What a <see cref="RecordReplayTransport"/> redacts in recordings, match keys and log lines. The defaults
    /// (<see cref="CreateDefault"/>) are the sensitive header, query-parameter and JSON field names TurboHTTP
    /// shares with the Observability redaction policy and the HTTP Monitor. Redaction is on by default.
    /// </summary>
    /// <remarks>
    /// The name sets are mutable; a transport copies the policy when it is constructed
    /// (<see cref="RecordReplayTransportOptions.RedactionPolicy"/>).
    /// </remarks>
    public sealed class RecordReplayRedactionPolicy
    {
        /// <summary>The default <see cref="RedactedValue"/>: <c>[REDACTED]</c>, the placeholder every module uses.</summary>
        public static readonly string DefaultRedactedValue = RedactionDefaults.Placeholder;

        /// <summary>
        /// Header names whose values are replaced by <see cref="RedactedValue"/> (case-insensitive, exact name; see
        /// also <see cref="MatchSensitiveHeaderPatterns"/>).
        /// </summary>
        public HashSet<string> HeaderNames { get; }

        /// <summary>
        /// URL query parameter names whose values are replaced by <see cref="RedactedValue"/>; other parameters are
        /// recorded as they are. Matching is format-insensitive (see <see cref="ShouldRedactQueryParameter"/>).
        /// </summary>
        public HashSet<string> QueryParameterNames { get; }

        /// <summary>
        /// JSON body field names whose whole values are replaced by <see cref="RedactedValue"/> (also form fields).
        /// Matching is format-insensitive (see <see cref="ShouldRedactJsonField"/>).
        /// </summary>
        public HashSet<string> JsonBodyFieldNames { get; }

        /// <summary>
        /// The text that replaces a redacted value (default <see cref="DefaultRedactedValue"/>). A transport
        /// uses <see cref="DefaultRedactedValue"/> when this is <c>null</c>.
        /// </summary>
        public string RedactedValue { get; set; } = DefaultRedactedValue;

        /// <summary>
        /// Whether a header whose name contains <c>auth</c>, <c>token</c>, <c>secret</c>, <c>session</c>,
        /// <c>signature</c> or <c>password</c>, or ends in <c>-key</c> (case-insensitive), is redacted in addition to
        /// <see cref="HeaderNames"/> (for example <c>X-Authorization</c>, <c>X-Access-Token</c>,
        /// <c>PRIVATE-TOKEN</c>, <c>Ocp-Apim-Subscription-Key</c>). <c>true</c> when the constructor received no
        /// header list (the defaults, shared with the Observability redaction policy); <c>false</c> for an
        /// explicit list. Set it to <c>false</c> to record such headers unless they are in <see cref="HeaderNames"/>.
        /// </summary>
        public bool MatchSensitiveHeaderPatterns { get; set; }

        /// <summary>
        /// Creates a policy. A <c>null</c> list takes the shared default names for that part; an explicit list
        /// replaces the defaults (it does not add to them).
        /// </summary>
        /// <param name="headerNames">Sensitive header names (default: the shared header list and name pattern).</param>
        /// <param name="queryParameterNames">Sensitive query parameter names (default: the shared list).</param>
        /// <param name="jsonBodyFieldNames">Sensitive JSON/form body field names (default: the shared list).</param>
        public RecordReplayRedactionPolicy(
            IEnumerable<string> headerNames = null,
            IEnumerable<string> queryParameterNames = null,
            IEnumerable<string> jsonBodyFieldNames = null)
        {
            HeaderNames = new HashSet<string>(
                headerNames ?? SensitiveHeaders.DefaultNames,
                StringComparer.OrdinalIgnoreCase);
            MatchSensitiveHeaderPatterns = headerNames == null;
            QueryParameterNames = new HashSet<string>(
                queryParameterNames ?? RedactionDefaults.QueryParameterNames,
                StringComparer.OrdinalIgnoreCase);
            JsonBodyFieldNames = new HashSet<string>(
                jsonBodyFieldNames ?? RedactionDefaults.JsonFieldNames,
                StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>Creates a policy with every default: the shared header, query-parameter and JSON field names.</summary>
        public static RecordReplayRedactionPolicy CreateDefault()
        {
            return new RecordReplayRedactionPolicy();
        }

        /// <summary>
        /// Whether a header's value is redacted: its name is in <see cref="HeaderNames"/> (case-insensitive) or,
        /// with <see cref="MatchSensitiveHeaderPatterns"/>, matches the default credential name pattern.
        /// </summary>
        public bool ShouldRedactHeader(string headerName)
        {
            if (string.IsNullOrWhiteSpace(headerName))
                return false;

            return HeaderNames.Contains(headerName)
                   || (MatchSensitiveHeaderPatterns && SensitiveHeaders.MatchesPattern(headerName.Trim()));
        }

        /// <summary>
        /// Whether the value of a URL query parameter is redacted (in the stored URL, the match key and URL-bearing
        /// headers). Matching ignores case and the separators <c>_</c>, <c>-</c>, <c>.</c> and spaces, as in
        /// <see cref="ShouldRedactJsonField"/>, so <c>access_token</c> also covers <c>access-token</c> and
        /// <c>accessToken</c>, and <c>client_secret</c> covers <c>clientSecret</c>.
        /// </summary>
        public bool ShouldRedactQueryParameter(string queryKey)
        {
            return MatchesNormalized(QueryParameterNames, queryKey);
        }

        /// <summary>
        /// Whether a JSON body field is redacted. Matching ignores case and the separators
        /// <c>_</c>, <c>-</c>, <c>.</c> and spaces, so <c>access_token</c>, <c>accessToken</c> and
        /// <c>Access-Token</c> are the same name.
        /// </summary>
        public bool ShouldRedactJsonField(string fieldName)
        {
            return MatchesNormalized(JsonBodyFieldNames, fieldName);
        }

        /// <summary>
        /// Whether an <c>application/x-www-form-urlencoded</c> body field is redacted: it matches
        /// <see cref="JsonBodyFieldNames"/> or <see cref="QueryParameterNames"/> (format-insensitive,
        /// as in <see cref="ShouldRedactJsonField"/>).
        /// </summary>
        public bool ShouldRedactFormField(string fieldName)
        {
            return MatchesNormalized(JsonBodyFieldNames, fieldName)
                || MatchesNormalized(QueryParameterNames, fieldName);
        }

        private static bool MatchesNormalized(HashSet<string> names, string candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate) || names.Count == 0)
                return false;
            if (names.Contains(candidate))
                return true;

            var normalized = RedactionDefaults.NormalizeFieldName(candidate);
            foreach (var name in names)
            {
                if (string.Equals(RedactionDefaults.NormalizeFieldName(name), normalized, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }
    }

    /// <summary>Settings of a <see cref="RecordReplayTransport"/>, read once by its constructor.</summary>
    public sealed class RecordReplayTransportOptions
    {
        /// <summary>Whether the transport records, replays or passes requests through (default <see cref="RecordReplayMode.Passthrough"/>).</summary>
        public RecordReplayMode Mode { get; set; } = RecordReplayMode.Passthrough;

        /// <summary>
        /// The recording file: written by <see cref="RecordReplayMode.Record"/>, read by
        /// <see cref="RecordReplayMode.Replay"/> (which throws when it does not exist). Required in both modes.
        /// </summary>
        public string RecordingPath { get; set; }

        /// <summary>
        /// What <see cref="RecordReplayMode.Replay"/> does with a request no recorded entry matches (default
        /// <see cref="RecordReplayMismatchPolicy.Strict"/>). Ignored by the other modes.
        /// </summary>
        public RecordReplayMismatchPolicy MismatchPolicy { get; set; } = RecordReplayMismatchPolicy.Strict;

        /// <summary>
        /// What recordings redact (default: <see cref="RecordReplayRedactionPolicy.CreateDefault"/>). The transport
        /// copies the policy when it is constructed: later changes to its name sets or
        /// <see cref="RecordReplayRedactionPolicy.RedactedValue"/> do not affect that transport, and a <c>null</c>
        /// <see cref="RecordReplayRedactionPolicy.RedactedValue"/> is replaced by
        /// <see cref="RecordReplayRedactionPolicy.DefaultRedactedValue"/>.
        /// </summary>
        public RecordReplayRedactionPolicy RedactionPolicy { get; set; } = RecordReplayRedactionPolicy.CreateDefault();

        /// <summary>Whether disposing a <see cref="RecordReplayMode.Record"/> transport saves the recording (default <c>true</c>).</summary>
        public bool AutoFlushOnDispose { get; set; } = true;

        /// <summary>
        /// Receives diagnostic lines (replay mismatches, relaxed matches, bodies not compared). Lines carry only
        /// redacted URLs and keys. <c>null</c> (the default) discards them.
        /// </summary>
        public Action<string> Logger { get; set; }

        /// <summary>
        /// Request headers that enter the replay match key (default: Accept, Accept-Encoding, Content-Type,
        /// Content-Encoding). Naming a header that is excluded by default (Authorization, Cookie, ...) opts it
        /// in; a header the redaction policy covers is then stored only as an HMAC-SHA256 under the
        /// recording's key salt. That salt is stored in the recording file so Replay can recompute the key,
        /// so the HMAC does not protect a low-entropy value: anyone with the file can test guesses against it.
        /// Opt in only high-entropy values (random bearer tokens), never passwords or short codes.
        /// A URL-valued header (Referer, ...) enters the key redacted, as it is stored, and a digest header
        /// (Content-Digest, Repr-Digest, Digest, Content-MD5) only when redaction leaves the body as it was sent.
        /// </summary>
        public IEnumerable<string> MatchHeaderNames { get; set; }

        /// <summary>
        /// Request headers kept out of the replay match key, in addition to the default exclusions (volatile
        /// headers such as Date and trace ids, and credentials such as Authorization and Cookie). An exclusion
        /// wins over <see cref="MatchHeaderNames"/>.
        /// </summary>
        public IEnumerable<string> ExcludedMatchHeaderNames { get; set; }

        /// <summary>
        /// Largest response body recorded, in bytes (default 16 MB). A larger response fails the request
        /// with a clear <see cref="UHttpException"/> instead of being truncated, and the recording is then
        /// incomplete: <see cref="RecordReplayTransport.SaveRecordings"/> throws and writes no file. The limit
        /// also bounds a <c>gzip</c>/<c>deflate</c> response or request body decoded for redaction. A request body
        /// above it is not compared (its key carries <c>body-not-compared</c>) and is recorded as the placeholder;
        /// Replay decodes under its own limit, so give it the one Record had. The limit is per body:
        /// <see cref="MaxTotalRecordBytes"/> limits the whole recording, and Replay loads a file of any size
        /// Record wrote.
        /// </summary>
        public long MaxRecordBytes { get; set; } = RecordReplayTransport.DefaultMaxRecordBytes;

        /// <summary>
        /// Most request and response body bytes one <see cref="RecordReplayMode.Record"/> transport records in
        /// total, or <c>null</c> (the default) for no limit. Bodies count as they are stored, after decoding and
        /// redaction, and stay in memory until the transport is released, so this bounds the memory a long
        /// session holds for bodies. Headers, URLs and the base64 expansion in the file do not count.
        /// </summary>
        /// <remarks>
        /// Reaching the limit fails like <see cref="MaxRecordBytes"/>: an exchange that does not fit is not
        /// recorded, its request fails with a <see cref="UHttpException"/> that names this option (the server has
        /// already answered it; a request that failed anyway keeps its own error), and the recording is then
        /// incomplete, so <see cref="RecordReplayTransport.SaveRecordings"/> throws and writes no file. A recording
        /// saved before that stays as it was. A negative value counts as 0.
        /// </remarks>
        public long? MaxTotalRecordBytes { get; set; }
    }

    /// <summary>
    /// Transport wrapper that records HTTP interactions to disk or replays them deterministically.
    /// Uses schema-versioned DTOs and a stable request key for replay matching.
    /// </summary>
    /// <remarks>
    /// The request key holds the method, the redacted URL, the match headers and a hash of the whole request
    /// body (SHA-256, or HMAC-SHA256 under the recording's salt), taken after body redaction and fed in chunks.
    /// A stream-backed body is hashed through a fresh read session when it can be read again (a file body, a
    /// seekable stream, a body factory). A non-replayable stream, or a stream-backed JSON, form or multipart
    /// body (which would be hashed unredacted), is not read: its key carries <c>body-not-compared</c>, the
    /// recording logs that, and a mismatch message says so, so such requests match whatever body they send.
    /// A JSON, form or multipart body is told by its Content-Type; without one, a body that starts like a JSON object
    /// or array counts as JSON, and other text that starts like a form (<c>name=value&amp;...</c>) and has a sensitive
    /// field counts as a form. One sent with a <c>gzip</c>, <c>x-gzip</c> or <c>deflate</c> coding is decoded before
    /// it is redacted, hashed and stored, up to <see cref="RecordReplayTransportOptions.MaxRecordBytes"/>. When it
    /// cannot be decoded, a response fails the recording, and a request body is stored as the redaction placeholder
    /// and marked <c>body-not-compared</c>. So is a request body whose Content-Type names several media types, one of
    /// them redactable; such a response is stored as the placeholder. A response whose coding is cut or fails its
    /// checksum counts as one that cannot be decoded, unless the exchange failed anyway; a cut request body is taken
    /// for what the platform decodes of it, as recordings have always done, so that they keep matching. A coded body
    /// without a Content-Type is decoded to be checked, under the same rules. A JSON, form or multipart body that
    /// cannot be parsed is stored as the placeholder; a request body like that is also marked
    /// <c>body-not-compared</c> when it was sent with a content coding or without a media type. Digest headers of a
    /// body that is not stored as it was sent are dropped.
    /// A query component without <c>=</c> (such as <c>?SIGNEDTOKEN</c>) is stored, and matched, as the redaction
    /// placeholder, and URL-valued response headers lose their fragment.
    /// </remarks>
    public sealed partial class RecordReplayTransport : IHttpTransport
    {
        // Version 2 (#1079): RequestBodyHash and the body part of RequestKey are computed over the redacted
        // request body. Version 1 files hashed the raw body; Replay still loads them and matches raw bodies.
        private const int RecordingSchemaVersion = 2;
        private const int RawBodyHashSchemaVersion = 1;
        private const int KeySaltBytes = 32;
        private const int DrainChunkBytes = 16 * 1024;

        /// <summary>Default for <see cref="RecordReplayTransportOptions.MaxRecordBytes"/> (16 MB).</summary>
        public const long DefaultMaxRecordBytes = 16L * 1024 * 1024;
        private const string EmptyBodyHash = "sha256:empty";
        // Key body part of a request whose body is not read (see the class remarks, #1080).
        private const string BodyNotComparedHash = "body-not-compared";
        private static readonly Encoding Utf8 = new UTF8Encoding(false);
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);

        private static readonly string[] DefaultMatchHeaders =
        {
            "Accept",
            "Accept-Encoding",
            "Content-Type",
            "Content-Encoding"
        };

        private static readonly string[] DefaultExcludedMatchHeaders =
        {
            "Date",
            "Age",
            "X-Request-ID",
            "X-Correlation-ID",
            "X-Trace-ID",
            "X-Span-ID",
            "Traceparent",
            "Tracestate",
            "Authorization",
            "Proxy-Authorization",
            "Cookie",
            "Set-Cookie",
            "WWW-Authenticate"
        };

        private readonly IHttpTransport _innerTransport;
        private readonly RecordReplayMode _mode;
        private readonly string _recordingPath;
        private readonly RecordReplayMismatchPolicy _mismatchPolicy;
        // Immutable copy of the caller's policy (#1083).
        private readonly RedactionSnapshot _redactionPolicy;
        private readonly bool _autoFlushOnDispose;
        private readonly Action<string> _logger;
        private readonly HashSet<string> _matchHeaders;
        private readonly HashSet<string> _excludedMatchHeaders;
        private readonly long _maxRecordBytes;
        // Null: no limit on the whole recording.
        private readonly long? _maxTotalRecordBytes;
        // Body bytes of the queued entries and of those being delivered. Interlocked, see TryReserveBodyBytes.
        private long _recordedBodyBytes;
        // Per-recording salt for the HMAC of sensitive match-key header values and request body hashes.
        // Generated in Record mode, read from the file in Replay mode (null for older files: raw keys).
        private byte[] _keySalt;
        // Replay of a version-1 file: request keys hash the raw body. Set once by the constructor.
        private bool _rawBodyRequestKeys;
        private string _recordingFailure;
        private readonly ConcurrentQueue<RecordingEntryDto> _recordedEntries = new ConcurrentQueue<RecordingEntryDto>();
        private readonly ConcurrentDictionary<string, ConcurrentQueue<ReplayNode>> _replayByRequestKey =
            new ConcurrentDictionary<string, ConcurrentQueue<ReplayNode>>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, ConcurrentQueue<ReplayNode>> _replayByRelaxedKey =
            new ConcurrentDictionary<string, ConcurrentQueue<ReplayNode>>(StringComparer.Ordinal);
        private readonly object _saveLock = new object();

        private int _disposed;
        private long _sequence;
        private long _createdUtcTicks = DateTime.UtcNow.Ticks;

        private sealed class ReplayNode
        {
            private int _consumed;
            public RecordingEntryDto Entry { get; }

            public ReplayNode(RecordingEntryDto entry)
            {
                Entry = entry;
            }

            public bool TryConsume()
            {
                return Interlocked.CompareExchange(ref _consumed, 1, 0) == 0;
            }
        }

        public RecordReplayTransport(IHttpTransport innerTransport, RecordReplayTransportOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));

            _innerTransport = innerTransport;
            _mode = options.Mode;
            _recordingPath = options.RecordingPath;
            _mismatchPolicy = options.MismatchPolicy;
            _redactionPolicy = new RedactionSnapshot(options.RedactionPolicy ?? RecordReplayRedactionPolicy.CreateDefault());
            _autoFlushOnDispose = options.AutoFlushOnDispose;
            _logger = options.Logger;
            _matchHeaders = new HashSet<string>(
                options.MatchHeaderNames ?? DefaultMatchHeaders,
                StringComparer.OrdinalIgnoreCase);
            _excludedMatchHeaders = new HashSet<string>(
                DefaultExcludedMatchHeaders,
                StringComparer.OrdinalIgnoreCase);
            _maxRecordBytes = Math.Max(0L, options.MaxRecordBytes);
            _maxTotalRecordBytes = options.MaxTotalRecordBytes.HasValue
                ? Math.Max(0L, options.MaxTotalRecordBytes.Value)
                : (long?)null;

            // A header the caller names in MatchHeaderNames is matched even if excluded by default
            // (Authorization, Cookie, ...): its value enters the key only as a salted HMAC.
            if (options.MatchHeaderNames != null)
            {
                foreach (var headerName in options.MatchHeaderNames)
                {
                    if (!string.IsNullOrWhiteSpace(headerName))
                        _excludedMatchHeaders.Remove(headerName);
                }
            }

            if (options.ExcludedMatchHeaderNames != null)
            {
                foreach (var headerName in options.ExcludedMatchHeaderNames)
                {
                    if (!string.IsNullOrWhiteSpace(headerName))
                        _excludedMatchHeaders.Add(headerName);
                }
            }

            if (_mode != RecordReplayMode.Passthrough && string.IsNullOrWhiteSpace(_recordingPath))
            {
                throw new ArgumentException(
                    "RecordingPath is required when mode is Record or Replay.",
                    nameof(options));
            }

            if (_mode != RecordReplayMode.Replay && _innerTransport == null)
            {
                throw new ArgumentNullException(
                    nameof(innerTransport),
                    "Inner transport is required for Record and Passthrough modes.");
            }

            if (_mode == RecordReplayMode.Replay)
            {
                LoadRecordings();
                if (_innerTransport == null && _mismatchPolicy != RecordReplayMismatchPolicy.Strict)
                {
                    Log($"RecordReplay: MismatchPolicy={_mismatchPolicy} has no inner transport. " +
                        "Unmatched requests fail as under Strict and are logged.");
                }
            }
            else
            {
                _keySalt = new byte[KeySaltBytes];
                using (var rng = RandomNumberGenerator.Create())
                {
                    rng.GetBytes(_keySalt);
                }
            }
        }

        public RecordReplayTransport(
            IHttpTransport innerTransport,
            string recordingPath,
            RecordReplayMode mode = RecordReplayMode.Passthrough)
            : this(
                  innerTransport,
                  new RecordReplayTransportOptions
                  {
                      Mode = mode,
                      RecordingPath = recordingPath
                  })
        {
        }

        public async Task DispatchAsync(
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            CancellationToken cancellationToken = default)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            if (context == null) throw new ArgumentNullException(nameof(context));
            ThrowIfDisposed();

            context.SetState(TransportBehaviorFlags.SelfDrainsResponseBody, true);
            var safeHandler = HandlerCallbackSafetyWrapper.Wrap(handler, context);
            if (_mode == RecordReplayMode.Passthrough)
            {
                if (_innerTransport == null)
                    throw new InvalidOperationException("No inner transport configured for passthrough mode.");

                await _innerTransport.DispatchAsync(request, safeHandler, context, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            if (_mode == RecordReplayMode.Record)
            {
                await DispatchRecordAsync(request, safeHandler, context, cancellationToken).ConfigureAwait(false);
                return;
            }

            string requestBodyHash;
            bool bodyRedacted;
            if (request.Content.TryGetBufferedData(out var bufferedBody))
            {
                requestBodyHash = ComputeKeyBodyHash(bufferedBody, request.Headers, out bodyRedacted);
            }
            else
            {
                requestBodyHash = await ComputeStreamingBodyHashAsync(request, cancellationToken).ConfigureAwait(false);
                bodyRedacted = UnreadBodyMayNeedRedaction(request.Headers, requestBodyHash);
            }

            if (TryResolveReplay(request, requestBodyHash, bodyRedacted, out var entry, out var fallbackToInner, out var mismatchMessage))
            {
                safeHandler.OnRequestStart(request, context);
                cancellationToken.ThrowIfCancellationRequested();
                await DriveReplayHandlerAsync(safeHandler, entry, context).ConfigureAwait(false);
                return;
            }

            if (fallbackToInner)
            {
                await _innerTransport.DispatchAsync(request, safeHandler, context, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            safeHandler.OnRequestStart(request, context);
            cancellationToken.ThrowIfCancellationRequested();
            safeHandler.OnResponseError(new UHttpException(
                new UHttpError(UHttpErrorType.Unknown, mismatchMessage)), context);
        }

        /// <summary>
        /// Writes everything recorded so far to <see cref="RecordReplayTransportOptions.RecordingPath"/>, replacing
        /// the file there; does nothing outside <see cref="RecordReplayMode.Record"/>. It can be called again:
        /// each call writes the whole recording. The entries go one at a time into a temporary file next to the
        /// recording (its name plus <c>.tmp-</c> and a random id), which then takes the recording's place, so a
        /// save that fails leaves the previous file as it was.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// The recording is incomplete, for example because a body exceeded
        /// <see cref="RecordReplayTransportOptions.MaxRecordBytes"/> or
        /// <see cref="RecordReplayTransportOptions.MaxTotalRecordBytes"/>, or it cannot be written as JSON.
        /// </exception>
        /// <exception cref="IOException">
        /// The temporary file cannot be written or cannot take the recording's place; the previous recording is kept.
        /// </exception>
        /// <exception cref="UnauthorizedAccessException">
        /// Access to the directory or the recording is denied; the previous recording is kept.
        /// </exception>
        public void SaveRecordings()
        {
            if (_mode != RecordReplayMode.Record)
                return;

            var failure = Volatile.Read(ref _recordingFailure);
            if (failure != null)
            {
                throw new InvalidOperationException(
                    "RecordReplayTransport: the recording is incomplete and was not written. " + failure);
            }

            lock (_saveLock)
            {
                var entries = _recordedEntries
                    .ToArray()
                    .OrderBy(e => e.Sequence)
                    .ToList();

                var recordingFile = new RecordingFileDto
                {
                    Version = RecordingSchemaVersion,
                    KeySalt = _keySalt != null ? Convert.ToBase64String(_keySalt) : null,
                    CreatedUtcTicks = _createdUtcTicks,
                    UpdatedUtcTicks = DateTime.UtcNow.Ticks,
                    Entries = entries
                };

                var directory = Path.GetDirectoryName(_recordingPath);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                ReplaceRecordingFile(recordingFile);
            }
        }

        public void Dispose()
        {
            if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
                return;

            Exception disposeException = null;

            try
            {
                if (_mode == RecordReplayMode.Record && _autoFlushOnDispose)
                {
                    SaveRecordings();
                }
            }
            catch (Exception ex)
            {
                disposeException = ex;
                Log(ex.Message);
            }

            try
            {
                _innerTransport?.Dispose();
            }
            catch (Exception ex)
            {
                disposeException = disposeException == null
                    ? ex
                    : new AggregateException(disposeException, ex);
            }

            if (disposeException != null)
            {
                TurboDiagnostics.Log("[TurboHTTP] RecordReplayTransport dispose error", disposeException);
            }
        }

        private async Task DispatchRecordAsync(
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            CancellationToken cancellationToken)
        {
            if (_innerTransport == null)
                throw new InvalidOperationException("Record mode requires an inner transport.");

            // A stream-backed body is hashed before the inner transport sends it: afterwards a replayable body
            // could still be in use by that send (a server may answer before the upload ends).
            string streamingBodyHash = null;
            if (!request.Content.TryGetBufferedData(out _))
            {
                streamingBodyHash = await ComputeStreamingBodyHashAsync(request, cancellationToken)
                    .ConfigureAwait(false);
            }

            var recordingHandler = new RecordingHandler(this, request, handler, cancellationToken, streamingBodyHash);

            try
            {
                await _innerTransport.DispatchAsync(request, recordingHandler, context, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // One clause: under IL2CPP an exception thrown by an earlier clause of a filtered try is
                // caught by a later one (#320).
                if (ex is OperationCanceledException)
                {
                    recordingHandler.DisposeBufferedBody();
                    throw;
                }

                var httpError = ex as UHttpException;
                if (httpError?.HttpError != null && httpError.HttpError.Type == UHttpErrorType.Cancelled)
                {
                    recordingHandler.DisposeBufferedBody();
                    throw new OperationCanceledException(httpError.HttpError.Message, httpError, cancellationToken);
                }

                if (!recordingHandler.TerminalCallbackSeen)
                {
                    recordingHandler.OnResponseError(
                        httpError ?? new UHttpException(new UHttpError(UHttpErrorType.Unknown, ex.Message, ex)),
                        context);
                    return;
                }

                throw;
            }
        }

        private bool TryResolveReplay(
            UHttpRequest request,
            string requestBodyHash,
            bool bodyRedacted,
            out RecordingEntryDto entry,
            out bool fallbackToInner,
            out string mismatchMessage)
        {
            entry = null;
            fallbackToInner = false;
            mismatchMessage = null;

            var normalizedUrl = NormalizeUri(request.Uri);
            var strictKey = BuildRequestKey(
                request.Method.ToUpperString(), normalizedUrl, request.Headers, requestBodyHash, bodyRedacted);
            if (TryDequeue(_replayByRequestKey, strictKey, out entry))
            {
                return true;
            }

            if (_mismatchPolicy == RecordReplayMismatchPolicy.Relaxed)
            {
                var relaxedKey = BuildRelaxedKey(request.Method.ToUpperString(), normalizedUrl);
                if (TryDequeue(_replayByRelaxedKey, relaxedKey, out entry))
                {
                    Log($"RecordReplay mismatch relaxed: using relaxed key match for '{request.Method} {normalizedUrl}'.");
                    return true;
                }
            }

            var displayKey = BuildDisplayKey(
                request.Method.ToUpperString(), normalizedUrl, request.Headers, requestBodyHash, bodyRedacted);
            mismatchMessage =
                $"No replay recording matched request key '{displayKey}'. " +
                $"Mode={_mode}, MismatchPolicy={_mismatchPolicy}, RecordingPath='{_recordingPath}'.";
            if (requestBodyHash == BodyNotComparedHash)
                mismatchMessage += " " + BodyNotComparedNote;

            if (_mismatchPolicy == RecordReplayMismatchPolicy.Warn && _innerTransport != null)
            {
                Log(mismatchMessage);
                fallbackToInner = true;
            }
            else if (_mismatchPolicy == RecordReplayMismatchPolicy.Relaxed && _innerTransport != null)
            {
                Log(mismatchMessage + " Falling back to inner transport due to Relaxed policy.");
                fallbackToInner = true;
            }
            else if (_mismatchPolicy != RecordReplayMismatchPolicy.Strict)
            {
                // Warn/Relaxed without an inner transport (#1073): nothing to fall back to, so the request fails
                // as under Strict, but the mismatch is still reported as the policy promises.
                mismatchMessage += " " + NoInnerTransportNote;
                Log(mismatchMessage);
            }

            return false;
        }

        private void LoadRecordings()
        {
            if (!File.Exists(_recordingPath))
            {
                throw new FileNotFoundException(
                    $"Recording file was not found for replay mode: '{_recordingPath}'.",
                    _recordingPath);
            }

            // The file is the bound: the parser cap is raised to its size so a recording above the 16 MiB
            // default for network JSON still loads (#1084). Record limits each response (MaxRecordBytes),
            // not the file, so a cap sized from MaxRecordBytes would still reject recordings Record wrote.
            var fileBytes = new FileInfo(_recordingPath).Length;
            var json = File.ReadAllText(_recordingPath, Utf8);
            var rawObject = DeserializeJson(json, (int)Math.Min(fileBytes, int.MaxValue));
            var recordingFile = FromSerializableObject(rawObject);
            if (recordingFile == null)
                throw new InvalidOperationException("Recording file deserialized to null.");

            if (recordingFile.Version != RecordingSchemaVersion &&
                recordingFile.Version != RawBodyHashSchemaVersion)
            {
                throw new InvalidOperationException(
                    $"Unsupported recording schema version {recordingFile.Version}. " +
                    $"Expected {RawBodyHashSchemaVersion} or {RecordingSchemaVersion}.");
            }

            _rawBodyRequestKeys = recordingFile.Version == RawBodyHashSchemaVersion;

            _keySalt = string.IsNullOrEmpty(recordingFile.KeySalt)
                ? null
                : Convert.FromBase64String(recordingFile.KeySalt);

            _createdUtcTicks = recordingFile.CreatedUtcTicks > 0
                ? recordingFile.CreatedUtcTicks
                : DateTime.UtcNow.Ticks;

            if (recordingFile.Entries == null || recordingFile.Entries.Count == 0)
                return;

            foreach (var entry in recordingFile.Entries.OrderBy(e => e.Sequence))
            {
                var requestKey = string.IsNullOrEmpty(entry.RequestKey)
                    ? BuildRequestKeyFromEntry(entry)
                    : entry.RequestKey;

                var node = new ReplayNode(entry);
                _replayByRequestKey
                    .GetOrAdd(requestKey, _ => new ConcurrentQueue<ReplayNode>())
                    .Enqueue(node);

                var relaxedKey = BuildRelaxedKey(entry.Method, entry.Url);
                _replayByRelaxedKey
                    .GetOrAdd(relaxedKey, _ => new ConcurrentQueue<ReplayNode>())
                    .Enqueue(node);
            }
        }

        // Returns null when the response body cannot be recorded (the recording has then failed). The entry owns its
        // bodies: responseBody must belong to the caller alone, which may read it afterwards but not change it, and
        // may itself become the entry's body.
        private RecordingEntryDto CreateEntry(
            UHttpRequest request,
            string streamingBodyHash,
            HttpStatusCode? statusCode,
            HttpHeaders responseHeaders,
            byte[] responseBody,
            UHttpError error,
            bool threwException)
        {
            var normalizedUrl = NormalizeUri(request.Uri);
            byte[] redactedRequestBody = null;
            string requestHash;
            bool requestBodyRedacted;
            if (request.Content.TryGetBufferedData(out var bufferedRequestBody))
            {
                // The HMAC key (KeySalt) is stored in the file, so the digest is taken over the redacted body:
                // a redacted value never enters it and cannot be guessed from it (#1079). Replay prepares the
                // incoming request the same way before hashing (ComputeKeyBodyHash).
                var recordedBody = PrepareRequestBody(
                    bufferedRequestBody, request.Headers, out requestBodyRedacted, out var compared);
                requestHash = compared ? ComputeBodyHash(recordedBody, _keySalt) : BodyNotComparedHash;
                // The caller may reuse the request's own memory before the recording is saved.
                redactedRequestBody = requestBodyRedacted || recordedBody.IsEmpty
                    ? ToExactByteArray(recordedBody)
                    : recordedBody.ToArray();
            }
            else
            {
                requestHash = streamingBodyHash ?? BodyNotComparedHash;
                requestBodyRedacted = UnreadBodyMayNeedRedaction(request.Headers, requestHash);
            }

            if (requestHash == BodyNotComparedHash)
            {
                Log(string.Format(
                    CultureInfo.InvariantCulture,
                    "RecordReplay: the request body of {0} {1} is not part of the match key. {2}",
                    request.Method.ToUpperString(),
                    normalizedUrl,
                    BodyNotComparedNote));
            }

            var requestKey = BuildRequestKey(
                request.Method.ToUpperString(),
                normalizedUrl,
                request.Headers,
                requestHash,
                requestBodyRedacted);

            // Stored as sent, Content-Encoding and Content-Length included, even when the stored body is decoded or
            // redacted: they say what the request was, and the key covers Content-Encoding.
            var requestHeaders = ToDictionary(request.Headers, redact: true);
            if (requestBodyRedacted)
                RemoveBodyDigests(requestHeaders);

            var recordedResponseHeaders = responseHeaders != null
                ? ToDictionary(responseHeaders, redact: true)
                : new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            // The body of a failed exchange was cut or never read, so its digest covers bytes nobody checked here.
            if (threwException)
                RemoveBodyDigests(recordedResponseHeaders);
            byte[] recordedResponseBody = null;
            if (responseBody != null && responseBody.Length > 0 &&
                !TryPrepareResponseBody(
                    responseBody,
                    threwException,
                    responseHeaders,
                    recordedResponseHeaders,
                    out recordedResponseBody,
                    out var bodyFailure))
            {
                MarkRecordingFailed(string.Format(
                    CultureInfo.InvariantCulture,
                    "Response body of {0} {1} could not be recorded: {2}",
                    request.Method.ToUpperString(),
                    normalizedUrl,
                    bodyFailure));
                return null;
            }

            return new RecordingEntryDto
            {
                RequestKey = requestKey,
                Method = request.Method.ToUpperString(),
                Url = normalizedUrl,
                RequestHeaders = requestHeaders,
                RequestBodyHash = requestHash,
                RequestBody = redactedRequestBody,
                StatusCode = statusCode.HasValue ? (int)statusCode.Value : 0,
                ResponseHeaders = recordedResponseHeaders,
                ResponseBody = recordedResponseBody,
                Error = ToErrorDto(error),
                ThrowsException = threwException
            };
        }

        // Counts the entry's bodies against MaxTotalRecordBytes. False when they do not fit: nothing is reserved then,
        // and an exchange that still fits is unaffected by the refused one. Requests may complete concurrently.
        private bool TryReserveBodyBytes(RecordingEntryDto entry)
        {
            if (!_maxTotalRecordBytes.HasValue)
                return true;

            var current = Interlocked.Read(ref _recordedBodyBytes);
            while (true)
            {
                if (entry.BodyBytes > _maxTotalRecordBytes.Value - current)
                    return false;

                var seen = Interlocked.CompareExchange(ref _recordedBodyBytes, current + entry.BodyBytes, current);
                if (seen == current)
                    return true;

                current = seen;
            }
        }

        // For a reserved entry that is not enqueued.
        private void ReleaseBodyBytes(RecordingEntryDto entry)
        {
            if (_maxTotalRecordBytes.HasValue)
                Interlocked.Add(ref _recordedBodyBytes, -entry.BodyBytes);
        }

        // For a reserved entry.
        private void Enqueue(RecordingEntryDto entry)
        {
            entry.Sequence = Interlocked.Increment(ref _sequence);
            entry.TimestampUtcTicks = DateTime.UtcNow.Ticks;
            _recordedEntries.Enqueue(entry);
        }

        private string FailTotalLimit(RecordingEntryDto entry)
        {
            var message = string.Format(
                CultureInfo.InvariantCulture,
                "Recording {0} {1} ({2} body bytes) exceeds RecordReplayTransportOptions.MaxTotalRecordBytes " +
                "({3} bytes for the whole recording; {4} already recorded). Recordings are never truncated: raise " +
                "MaxTotalRecordBytes or record a shorter session.",
                entry.Method,
                entry.Url,
                entry.BodyBytes,
                _maxTotalRecordBytes,
                Interlocked.Read(ref _recordedBodyBytes));
            MarkRecordingFailed(message);
            return message;
        }

        private static ValueTask DriveReplayHandlerAsync(
            IHttpHandler handler,
            RecordingEntryDto entry,
            RequestContext context)
        {
            if (entry == null)
                throw new InvalidOperationException("Replay transport produced a null recording entry.");

            var replayError = ToError(entry.Error);
            if (entry.ThrowsException || replayError != null)
            {
                handler.OnResponseError(new UHttpException(
                    replayError ?? new UHttpError(
                        UHttpErrorType.Unknown,
                        "Replay entry was marked as failed but did not include an error.")),
                    context);
                return default;
            }

            var responseHeaders = FromDictionary(entry.ResponseHeaders);
            var statusCode = entry.StatusCode <= 0
                ? (int)HttpStatusCode.OK
                : entry.StatusCode;

            var body = string.IsNullOrEmpty(entry.ResponseBodyBase64)
                ? ReadOnlyMemory<byte>.Empty
                : new ReadOnlyMemory<byte>(Convert.FromBase64String(entry.ResponseBodyBase64));
            return handler.OnResponseStartAsync(
                statusCode,
                responseHeaders,
                new BufferedResponseBodySource(body, HttpHeaders.Empty),
                context);
        }
        private void MarkRecordingFailed(string message)
        {
            Interlocked.CompareExchange(ref _recordingFailure, message, null);
            Log(message);
        }

        private void Log(string message)
        {
            _logger?.Invoke(message);
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(RecordReplayTransport));
        }

        private sealed class RecordingHandler : IHttpHandler
        {
            private readonly RecordReplayTransport _owner;
            private readonly IHttpHandler _inner;
            private readonly CancellationToken _cancellationToken;
            private readonly string _streamingBodyHash;
            private SegmentedBuffer _responseBody;
            private UHttpRequest _request;
            private HttpHeaders _responseHeaders;
            private int _statusCode;
            private bool _requestStarted;

            public RecordingHandler(
                RecordReplayTransport owner,
                UHttpRequest request,
                IHttpHandler inner,
                CancellationToken cancellationToken,
                string streamingBodyHash)
            {
                _owner = owner ?? throw new ArgumentNullException(nameof(owner));
                _request = request ?? throw new ArgumentNullException(nameof(request));
                _inner = inner ?? throw new ArgumentNullException(nameof(inner));
                _cancellationToken = cancellationToken;
                _streamingBodyHash = streamingBodyHash;
            }

            public bool TerminalCallbackSeen { get; private set; }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
                _request = request ?? _request;
                _requestStarted = true;
                _inner.OnRequestStart(_request, context);
            }

            public async ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                EnsureRequestStarted(context);
                _statusCode = statusCode;
                _responseHeaders = headers?.Clone() ?? new HttpHeaders();

                var bodyToForward = body;
                // The recorder's own copy of the body.
                byte[] received = null;
                // Set when the source was drained here, so the downstream handler needs a buffered one.
                HttpHeaders drainedTrailers = null;
                if (body != null)
                {
                    if (body.TryGetBufferedData(out var buffered))
                    {
                        if (buffered.Length > _owner._maxRecordBytes)
                        {
                            await DisposeSourceAsync(body, abort: true).ConfigureAwait(false);
                            FailOversize(buffered.Length, context);
                            return;
                        }

                        if (!buffered.IsEmpty)
                            received = buffered.ToArray();
                    }
                    else
                    {
                        // Streaming source (for example HTTP/1.1 over RawSocketTransport): drain it here,
                        // bounded by MaxRecordBytes, so the recording holds the whole body (#149), then
                        // hand the downstream handler a buffered copy. This handler owns the original source
                        // from here on and disposes it on every path.
                        try
                        {
                            var oversizeAt = await DrainIntoBufferAsync(body).ConfigureAwait(false);
                            if (oversizeAt > 0)
                            {
                                await DisposeSourceAsync(body, abort: true).ConfigureAwait(false);
                                FailOversize(oversizeAt, context);
                                return;
                            }

                            drainedTrailers = await body.GetTrailersAsync(_cancellationToken).ConfigureAwait(false)
                                              ?? HttpHeaders.Empty;
                        }
                        catch (OperationCanceledException)
                        {
                            await DisposeSourceAsync(body, abort: true).ConfigureAwait(false);
                            DisposeBufferedBody();
                            throw;
                        }
                        catch (UHttpException ex)
                        {
                            await DisposeSourceAsync(body, abort: true).ConfigureAwait(false);
                            OnResponseError(ex, context);
                            return;
                        }
                        catch (Exception ex)
                        {
                            await DisposeSourceAsync(body, abort: true).ConfigureAwait(false);
                            OnResponseError(
                                new UHttpException(new UHttpError(UHttpErrorType.Unknown, ex.Message, ex)),
                                context);
                            return;
                        }

                        await DisposeSourceAsync(body, abort: false).ConfigureAwait(false);
                        received = TakeBufferedBody();
                    }
                }

                // Before the downstream handler runs: the total limit must fail the request instead of delivering a
                // response the recording lacks, and the drain buffer is already gone when the downstream copy is made.
                RecordingEntryDto entry;
                try
                {
                    entry = _owner.CreateEntry(
                        _request,
                        _streamingBodyHash,
                        (HttpStatusCode)_statusCode,
                        _responseHeaders,
                        received,
                        error: null,
                        threwException: false);
                }
                catch
                {
                    if (body != null && drainedTrailers == null)
                        await DisposeSourceAsync(body, abort: true).ConfigureAwait(false);
                    throw;
                }

                if (entry != null && !_owner.TryReserveBodyBytes(entry))
                {
                    if (body != null && drainedTrailers == null)
                        await DisposeSourceAsync(body, abort: true).ConfigureAwait(false);

                    TerminalCallbackSeen = true;
                    _inner.OnResponseError(
                        new UHttpException(new UHttpError(UHttpErrorType.Unknown, _owner.FailTotalLimit(entry))),
                        context);
                    return;
                }

                TerminalCallbackSeen = true;

                try
                {
                    if (drainedTrailers != null)
                    {
                        // The caller may write into the array it receives, so it never gets the entry's.
                        var forwarded = received ?? Array.Empty<byte>();
                        if (received != null && ReferenceEquals(received, entry?.ResponseBody))
                            forwarded = (byte[])received.Clone();
                        bodyToForward = new BufferedResponseBodySource(forwarded, drainedTrailers);
                    }

                    // The downstream handler may hold the response for long: keep only what the entry stores.
                    received = null;

                    await _inner.OnResponseStartAsync(statusCode, headers, bodyToForward, context)
                        .ConfigureAwait(false);
                }
                catch
                {
                    if (entry != null)
                        _owner.ReleaseBodyBytes(entry);
                    throw;
                }

                if (entry != null)
                    _owner.Enqueue(entry);
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                EnsureRequestStarted(context);
                TerminalCallbackSeen = true;

                if (IsCallerCancellation(error))
                {
                    // The caller cancelled (for example mid-body, after the drain above rethrew and the inner
                    // transport's callback wrapper turned that into an error): nothing happened that a replay
                    // should reproduce, so no entry is recorded (#1086). The error still reaches the caller.
                    DisposeBufferedBody();
                }
                else
                {
                    var entry = _owner.CreateEntry(
                        _request,
                        _streamingBodyHash,
                        _responseHeaders != null ? (HttpStatusCode?)_statusCode : null,
                        _responseHeaders,
                        TakeBufferedBody(),
                        error?.HttpError,
                        threwException: true);
                    if (entry != null)
                    {
                        if (_owner.TryReserveBodyBytes(entry))
                            _owner.Enqueue(entry);
                        else
                            _owner.FailTotalLimit(entry);
                    }
                }

                _inner.OnResponseError(error, context);
            }

            // The error is, or wraps, a cancellation (CancellationClassification) or is typed Cancelled, and the
            // caller's token has fired.
            private bool IsCallerCancellation(UHttpException error)
            {
                if (error == null || !_cancellationToken.IsCancellationRequested)
                    return false;

                return error.HttpError?.Type == UHttpErrorType.Cancelled
                       || CancellationClassification.TryGetCallerCancellation(error, _cancellationToken, out _);
            }

            public void DisposeBufferedBody()
            {
                _responseBody?.Dispose();
                _responseBody = null;
            }

            // The drained bytes in one array the caller owns, or null when there are none; the pooled segments go back.
            private byte[] TakeBufferedBody()
            {
                if (_responseBody == null)
                    return null;

                try
                {
                    return _responseBody.ToArray();
                }
                finally
                {
                    DisposeBufferedBody();
                }
            }

            // Returns 0 when the body ended within MaxRecordBytes, else the byte count that exceeded it.
            private async ValueTask<long> DrainIntoBufferAsync(IResponseBodySource body)
            {
                var max = _owner._maxRecordBytes;
                var chunk = ByteArrayPool.Rent(DrainChunkBytes);
                try
                {
                    long total = 0;
                    while (true)
                    {
                        var read = await body.ReadAsync(chunk.AsMemory(0, DrainChunkBytes), _cancellationToken)
                            .ConfigureAwait(false);
                        if (read <= 0)
                            return 0;

                        total += read;
                        if (total > max)
                            return total;

                        if (_responseBody == null)
                            _responseBody = new SegmentedBuffer();

                        _responseBody.Write(chunk.AsSpan(0, read));
                    }
                }
                finally
                {
                    ByteArrayPool.Return(chunk);
                }
            }

            private void FailOversize(long observedBytes, RequestContext context)
            {
                DisposeBufferedBody();
                TerminalCallbackSeen = true;

                var message = string.Format(
                    CultureInfo.InvariantCulture,
                    "Response body of {0} {1} exceeds RecordReplayTransportOptions.MaxRecordBytes ({2} bytes; " +
                    "at least {3} bytes received). Recordings are never truncated: raise MaxRecordBytes " +
                    "or exclude this request from recording.",
                    _request.Method.ToUpperString(),
                    _owner.NormalizeUri(_request.Uri),
                    _owner._maxRecordBytes,
                    observedBytes);
                _owner.MarkRecordingFailed(message);
                _inner.OnResponseError(
                    new UHttpException(new UHttpError(UHttpErrorType.Unknown, message)),
                    context);
            }

            private static async ValueTask DisposeSourceAsync(IResponseBodySource body, bool abort)
            {
                try
                {
                    if (abort)
                        body.Abort();
                    await body.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    TurboDiagnostics.Log("[TurboHTTP] RecordReplayTransport body dispose failed", ex);
                }
            }

            private void EnsureRequestStarted(RequestContext context)
            {
                if (_requestStarted)
                    return;

                _requestStarted = true;
                _inner.OnRequestStart(_request, context);
            }
        }

        private sealed class RecordingFileDto
        {
            public int Version { get; set; }
            public string KeySalt { get; set; }
            public long CreatedUtcTicks { get; set; }
            public long UpdatedUtcTicks { get; set; }
            public List<RecordingEntryDto> Entries { get; set; } = new List<RecordingEntryDto>();
        }

        private sealed class RecordingEntryDto
        {
            public long Sequence { get; set; }
            public string RequestKey { get; set; }
            public string Method { get; set; }
            public string Url { get; set; }
            public Dictionary<string, List<string>> RequestHeaders { get; set; }
            public string RequestBodyHash { get; set; }
            // Record: the body as stored, base64 only in the file. Replay does not read it.
            public byte[] RequestBody { get; set; }
            public int StatusCode { get; set; }
            public Dictionary<string, List<string>> ResponseHeaders { get; set; }
            // Record: the body as stored, base64 only in the file.
            public byte[] ResponseBody { get; set; }
            // Replay: as read from the file, decoded when the entry is replayed.
            public string ResponseBodyBase64 { get; set; }
            public RecordingErrorDto Error { get; set; }
            public bool ThrowsException { get; set; }
            public long TimestampUtcTicks { get; set; }

            public long BodyBytes => (RequestBody?.LongLength ?? 0) + (ResponseBody?.LongLength ?? 0);
        }

        private sealed class RecordingErrorDto
        {
            public string Type { get; set; }
            public string Message { get; set; }
            public int? StatusCode { get; set; }
        }
    }
}
