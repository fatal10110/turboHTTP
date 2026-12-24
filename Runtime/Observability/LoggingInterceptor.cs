using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using TurboHTTP.Core;

namespace TurboHTTP.Observability
{
    /// <summary>
    /// Interceptor that logs HTTP requests and responses.
    /// Redaction is on by default at every log level: URL query values and user-info, and the
    /// values of the sensitive headers of the <see cref="RedactionPolicy"/> (Authorization, Cookie,
    /// API-key and token headers, ...) are replaced by <see cref="RedactionPolicy.RedactedValue"/>.
    /// </summary>
    public sealed class LoggingInterceptor : IHttpInterceptor
    {
        /// <summary>Maximum number of body bytes decoded into a log preview.</summary>
        internal const int MaxBodyPreviewBytes = 500;

        private const string HexDigits = "0123456789abcdef";

        private readonly Action<string> _log;
        private readonly LogLevel _logLevel;
        private readonly bool _logHeaders;
        private readonly bool _logBody;
        private readonly RedactionPolicy _redactionPolicy;

        /// <summary>Verbosity of <see cref="LoggingInterceptor"/>.</summary>
        public enum LogLevel
        {
            /// <summary>No logging.</summary>
            None,

            /// <summary>
            /// URL and status only: one request line (<c>-&gt; GET url</c>) and one response line
            /// (<c>&lt;- GET url -&gt; 200</c>), or an error line without the elapsed time.
            /// </summary>
            Minimal,

            /// <summary>
            /// <see cref="Minimal"/> plus the elapsed time: a completion line
            /// (<c>&lt;= GET url completed in Nms (B bytes)</c>), and the elapsed time on error lines.
            /// </summary>
            Standard,

            /// <summary>
            /// <see cref="Standard"/> plus the headers and the body preview, when enabled by the
            /// <c>logHeaders</c> and <c>logBody</c> constructor arguments.
            /// </summary>
            Detailed
        }

        /// <summary>
        /// Creates a logging interceptor.
        /// </summary>
        /// <param name="log">
        /// Log sink; <c>null</c> logs nothing and does no logging work, like <see cref="LogLevel.None"/>.
        /// </param>
        /// <param name="logLevel">Verbosity.</param>
        /// <param name="logHeaders">Log headers at <see cref="LogLevel.Detailed"/>.</param>
        /// <param name="logBody">
        /// Log a body preview at <see cref="LogLevel.Detailed"/> (bodies are not redacted). The preview
        /// is the first 500 bytes decoded as UTF-8 with control characters escaped (<c>\n</c>,
        /// <c>\r</c>, <c>\x1b</c>, ...); a body with a binary content type or a NUL byte is logged
        /// as <c>&lt;binary N bytes&gt;</c>.
        /// </param>
        /// <param name="redactionPolicy">
        /// The only control of header and URL redaction; <c>null</c> uses <see cref="RedactionPolicy.Default"/>.
        /// Add or remove sensitive headers with <see cref="RedactionPolicy.WithSensitiveHeaders"/> /
        /// <see cref="RedactionPolicy.WithoutSensitiveHeaders"/>, or list exactly the headers to redact with
        /// <see cref="RedactionPolicy(System.Collections.Generic.IEnumerable{string}, bool)"/> (an empty list
        /// redacts no header by name); keep raw URLs with
        /// <see cref="RedactionPolicy.WithQueryValueRedaction"/>(false).
        /// </param>
        public LoggingInterceptor(
            Action<string> log = null,
            LogLevel logLevel = LogLevel.Standard,
            bool logHeaders = false,
            bool logBody = false,
            RedactionPolicy redactionPolicy = null)
        {
            // Without a sink nobody receives the messages, so none are built (#1050).
            _log = log;
            _logLevel = log == null ? LogLevel.None : logLevel;
            _logHeaders = logHeaders;
            _logBody = logBody;
            _redactionPolicy = redactionPolicy ?? RedactionPolicy.Default;
        }

        /// <summary>
        /// Creates a logging interceptor whose header redaction can also be switched off with
        /// <paramref name="redactSensitiveHeaders"/>. Kept for compatibility: the redaction policy alone controls
        /// redaction in the other constructor.
        /// </summary>
        /// <param name="log">Log sink; <c>null</c> logs nothing.</param>
        /// <param name="logLevel">Verbosity (default <see cref="LogLevel.Standard"/>).</param>
        /// <param name="logHeaders">Log headers at <see cref="LogLevel.Detailed"/> (default <c>false</c>).</param>
        /// <param name="logBody">Log a body preview at <see cref="LogLevel.Detailed"/> (default <c>false</c>).</param>
        /// <param name="redactSensitiveHeaders">
        /// <c>true</c> uses <paramref name="redactionPolicy"/> as it is. <c>false</c> uses a copy of it without
        /// sensitive headers: its URL redaction (<see cref="RedactionPolicy.RedactQueryValues"/>) still applies.
        /// </param>
        /// <param name="redactionPolicy">
        /// Shared redaction policy; <c>null</c> uses <see cref="RedactionPolicy.Default"/>.
        /// </param>
        // The flag has no default value, so a call that omits it can only bind to the other constructor: two
        // all-optional constructors would make such calls ambiguous. C# has no syntax for optional parameters
        // before a required one, hence the attributes; they keep calls such as (sink, redactSensitiveHeaders: false)
        // compiling.
        [Obsolete("Control header redaction with redactionPolicy alone: omit redactSensitiveHeaders: true, and replace redactSensitiveHeaders: false with redactionPolicy: new RedactionPolicy(Array.Empty<string>()). Will be removed in v1.2.")]
        public LoggingInterceptor(
            [Optional, DefaultParameterValue(null)] Action<string> log,
            [Optional, DefaultParameterValue(LogLevel.Standard)] LogLevel logLevel,
            [Optional, DefaultParameterValue(false)] bool logHeaders,
            [Optional, DefaultParameterValue(false)] bool logBody,
            bool redactSensitiveHeaders,
            RedactionPolicy redactionPolicy = null)
            : this(
                log,
                logLevel,
                logHeaders,
                logBody,
                redactSensitiveHeaders ? redactionPolicy : WithoutHeaderRedaction(redactionPolicy))
        {
        }

        public DispatchFunc Wrap(DispatchFunc next)
        {
            if (next == null)
                throw new ArgumentNullException(nameof(next));

            return (request, handler, context, cancellationToken) =>
            {
                if (_logLevel == LogLevel.None)
                    return next(request, handler, context, cancellationToken);

                var displayUrl = EscapeForLog(_redactionPolicy.RedactUrl(request.Uri));
                LogRequest(request, displayUrl);

                return next(
                    request,
                    new LoggingHandler(
                        handler,
                        _log,
                        request,
                        displayUrl,
                        _logLevel,
                        _logHeaders,
                        _logBody,
                        _redactionPolicy,
                        context.Elapsed),
                    context,
                    cancellationToken);
            };
        }

        private void LogRequest(UHttpRequest request, string displayUrl)
        {
            var messageBuilder = new StringBuilder();
            messageBuilder.Append("-> ").Append(request.Method).Append(' ').Append(displayUrl);

            if (_logLevel >= LogLevel.Detailed && _logHeaders && request.Headers.Count > 0)
            {
                messageBuilder.Append("\n  Headers:");
                foreach (var header in request.Headers.Pairs)
                {
                    var value = _redactionPolicy.RedactHeaderValue(header.Key, header.Value);
                    messageBuilder.Append("\n    ");
                    AppendEscaped(messageBuilder, header.Key);
                    messageBuilder.Append(": ");
                    AppendEscaped(messageBuilder, value);
                }
            }

            if (_logLevel >= LogLevel.Detailed
                && _logBody)
            {
                if (request.TryGetBufferedContent(out var body) && !body.IsEmpty)
                {
                    int previewBytes = Math.Min(body.Length, MaxBodyPreviewBytes);
                    messageBuilder.Append("\n  Body: ");
                    AppendBodyPreview(
                        messageBuilder,
                        body.Span.Slice(0, previewBytes),
                        body.Length,
                        body.Length > previewBytes,
                        request.Headers.GetCombined("Content-Type"));
                }
                else if (request.Content != null && !request.Content.IsEmpty)
                {
                    var length = request.Content.Length.HasValue
                        ? request.Content.Length.Value.ToString()
                        : "unknown";
                    messageBuilder
                        .Append("\n  Body: <streaming body preview unavailable without buffering; length=")
                        .Append(length)
                        .Append("; replayability=")
                        .Append(request.Content.Replayability)
                        .Append('>');
                }
            }

            _log($"[TurboHTTP] {messageBuilder}");
        }

        internal static string FormatResponseHeaders(HttpHeaders headers, RedactionPolicy redactionPolicy)
        {
            if (headers == null || headers.Count == 0)
                return string.Empty;

            var builder = new StringBuilder();
            builder.Append("\n  Headers:");
            foreach (var header in headers.Pairs)
            {
                var value = redactionPolicy.RedactHeaderValue(header.Key, header.Value);
                builder.Append("\n    ");
                AppendEscaped(builder, header.Key);
                builder.Append(": ");
                AppendEscaped(builder, value);
            }

            return builder.ToString();
        }

        /// <summary>
        /// Appends a log-safe preview of a peer-controlled body: <c>&lt;binary N bytes&gt;</c> when the
        /// content type is binary or the preview holds a NUL byte (the
        /// <see cref="MonitorBinaryContent.IsLikelyBinaryPayload"/> heuristic), else the preview decoded as
        /// UTF-8 with control characters escaped and <c>...</c> when truncated.
        /// </summary>
        /// <param name="builder">Destination.</param>
        /// <param name="preview">The first bytes of the body (at most <see cref="MaxBodyPreviewBytes"/>).</param>
        /// <param name="totalLength">Body length reported in the binary marker.</param>
        /// <param name="truncated">The body is longer than <paramref name="preview"/>.</param>
        /// <param name="contentType">The body's Content-Type, or <c>null</c>.</param>
        internal static void AppendBodyPreview(
            StringBuilder builder,
            ReadOnlySpan<byte> preview,
            long totalLength,
            bool truncated,
            string contentType)
        {
            if (preview.IsEmpty)
                return;

            if (MonitorBinaryContent.IsBinaryContentType(contentType) || preview.IndexOf((byte)0) >= 0)
            {
                builder.Append("<binary ")
                    .Append(totalLength.ToString(CultureInfo.InvariantCulture))
                    .Append(" bytes>");
                return;
            }

            // Encoding.UTF8 replaces invalid sequences (including a sequence cut by the preview
            // limit) with U+FFFD instead of throwing.
            AppendEscaped(builder, Encoding.UTF8.GetString(preview));
            if (truncated)
                builder.Append("...");
        }

        /// <summary>
        /// Escapes characters that could forge log lines or drive a terminal: C0 controls
        /// (<c>\r</c>, <c>\n</c>, <c>\t</c>, <c>\0</c>, else <c>\xHH</c> such as <c>\x1b</c>), DEL
        /// (<c>\x7f</c>), C1 controls and the Unicode line/paragraph separators (<c>\uHHHH</c>).
        /// Returns <paramref name="value"/> itself when nothing needs escaping.
        /// </summary>
        internal static string EscapeForLog(string value)
        {
            if (value == null)
                return null;

            var firstUnsafe = IndexOfUnsafe(value);
            if (firstUnsafe < 0)
                return value;

            var builder = new StringBuilder(value.Length + 16);
            builder.Append(value, 0, firstUnsafe);
            AppendEscapedFrom(builder, value, firstUnsafe);
            return builder.ToString();
        }

        internal static void AppendEscaped(StringBuilder builder, string value)
        {
            if (string.IsNullOrEmpty(value))
                return;

            var firstUnsafe = IndexOfUnsafe(value);
            if (firstUnsafe < 0)
            {
                builder.Append(value);
                return;
            }

            builder.Append(value, 0, firstUnsafe);
            AppendEscapedFrom(builder, value, firstUnsafe);
        }

        private static int IndexOfUnsafe(string value)
        {
            for (int i = 0; i < value.Length; i++)
            {
                if (IsUnsafeForLog(value[i]))
                    return i;
            }

            return -1;
        }

        private static bool IsUnsafeForLog(char c)
        {
            return c < 0x20
                || (c >= 0x7F && c <= 0x9F)
                || c == '\u2028'
                || c == '\u2029';
        }

        private static void AppendEscapedFrom(StringBuilder builder, string value, int start)
        {
            for (int i = start; i < value.Length; i++)
            {
                var c = value[i];
                if (!IsUnsafeForLog(c))
                {
                    builder.Append(c);
                    continue;
                }

                switch (c)
                {
                    case '\r':
                        builder.Append("\\r");
                        break;
                    case '\n':
                        builder.Append("\\n");
                        break;
                    case '\t':
                        builder.Append("\\t");
                        break;
                    case '\0':
                        builder.Append("\\0");
                        break;
                    default:
                        if (c <= 0x7F)
                        {
                            builder.Append("\\x")
                                .Append(HexDigits[c >> 4])
                                .Append(HexDigits[c & 0xF]);
                        }
                        else
                        {
                            builder.Append("\\u")
                                .Append(HexDigits[(c >> 12) & 0xF])
                                .Append(HexDigits[(c >> 8) & 0xF])
                                .Append(HexDigits[(c >> 4) & 0xF])
                                .Append(HexDigits[c & 0xF]);
                        }

                        break;
                }
            }
        }

        /// <summary>The policy that redacts no header by name and keeps the URL redaction of <paramref name="policy"/>.</summary>
        private static RedactionPolicy WithoutHeaderRedaction(RedactionPolicy policy)
        {
            return new RedactionPolicy(
                Array.Empty<string>(),
                (policy ?? RedactionPolicy.Default).RedactQueryValues);
        }
    }
}
