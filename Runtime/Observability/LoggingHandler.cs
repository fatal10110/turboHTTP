using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Observability
{
    internal sealed class LoggingHandler : IHttpHandler
    {
        private readonly IHttpHandler _inner;
        private readonly Action<string> _log;
        private readonly UHttpRequest _request;
        private readonly string _displayUrl;
        private readonly LoggingInterceptor.LogLevel _logLevel;
        private readonly bool _logHeaders;
        private readonly bool _logBody;
        private readonly bool _redactSensitiveHeaders;
        private readonly RedactionPolicy _redactionPolicy;
        private readonly TimeSpan _started;

        private byte[] _bodyPreview;
        private int _bodyPreviewLength;
        private bool _bodyPreviewTruncated;
        private string _responseContentType;
        private long _bytesReceived;
        private int _statusCode;
        private int _completionLogged;

        internal LoggingHandler(
            IHttpHandler inner,
            Action<string> log,
            UHttpRequest request,
            string displayUrl,
            LoggingInterceptor.LogLevel logLevel,
            bool logHeaders,
            bool logBody,
            bool redactSensitiveHeaders,
            RedactionPolicy redactionPolicy,
            TimeSpan started)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _log = log ?? (_ => { });
            _request = request ?? throw new ArgumentNullException(nameof(request));
            _displayUrl = displayUrl ?? string.Empty;
            _logLevel = logLevel;
            _logHeaders = logHeaders;
            _logBody = logBody;
            _redactSensitiveHeaders = redactSensitiveHeaders;
            _redactionPolicy = redactionPolicy ?? throw new ArgumentNullException(nameof(redactionPolicy));
            _started = started;
        }

        public void OnRequestStart(UHttpRequest request, RequestContext context)
        {
            _inner.OnRequestStart(request, context);
        }

        public async ValueTask OnResponseStartAsync(
            int statusCode,
            HttpHeaders headers,
            IResponseBodySource body,
            RequestContext context)
        {
            _statusCode = statusCode;

            var builder = new StringBuilder();
            builder.Append("<- ")
                .Append(_request.Method)
                .Append(' ')
                .Append(_displayUrl)
                .Append(" -> ")
                .Append(statusCode);

            if (_logLevel >= LoggingInterceptor.LogLevel.Detailed && _logHeaders)
            {
                builder.Append(LoggingInterceptor.FormatResponseHeaders(
                    headers,
                    _redactSensitiveHeaders,
                    _redactionPolicy));
            }

            _log(GetLogPrefix() + builder);
            if (_logLevel >= LoggingInterceptor.LogLevel.Detailed && _logBody)
                _responseContentType = headers?.GetCombined("Content-Type");

            var finalizeOnReturn = true;
            var bodyToForward = body;
            if (body != null)
            {
                if (body.TryGetBufferedData(out var buffered) && !buffered.IsEmpty)
                {
                    CaptureBodyPreview(buffered);
                }
                else
                {
                    finalizeOnReturn = false;
                    bodyToForward = new ObservedResponseBodySource(
                        body,
                        CaptureBodyPreview,
                        completion => CompleteLogging(context, completion.Error));
                }
            }

            try
            {
                await _inner.OnResponseStartAsync(statusCode, headers, bodyToForward, context).ConfigureAwait(false);
            }
            finally
            {
                if (finalizeOnReturn)
                    CompleteLogging(context);
            }
        }

        public void OnResponseError(UHttpException error, RequestContext context)
        {
            try
            {
                LogError(error, context);
                _inner.OnResponseError(error, context);
            }
            finally
            {
                ReturnBodyPreviewBuffer();
            }
        }

        private void LogCompletion(RequestContext context)
        {
            var elapsed = context.Elapsed - _started;
            if (elapsed < TimeSpan.Zero)
                elapsed = TimeSpan.Zero;

            var builder = new StringBuilder();
            builder.Append("<= ")
                .Append(_request.Method)
                .Append(' ')
                .Append(_displayUrl)
                .Append(" completed in ")
                .Append(elapsed.TotalMilliseconds.ToString("F0"))
                .Append("ms")
                .Append(" (")
                .Append(_bytesReceived)
                .Append(" bytes)");

            if (_logLevel >= LoggingInterceptor.LogLevel.Detailed && _logBody && _bodyPreviewLength > 0)
            {
                builder.Append("\n  Body: ");
                LoggingInterceptor.AppendBodyPreview(
                    builder,
                    new ReadOnlySpan<byte>(_bodyPreview, 0, _bodyPreviewLength),
                    _bytesReceived,
                    _bodyPreviewTruncated,
                    _responseContentType);
            }

            _log(GetLogPrefix() + builder);
        }

        private void CaptureBodyPreview(ReadOnlyMemory<byte> chunkMemory)
        {
            var chunk = chunkMemory.Span;
            _bytesReceived += chunk.Length;

            if (_logLevel < LoggingInterceptor.LogLevel.Detailed || !_logBody || chunk.IsEmpty)
                return;

            if (_bodyPreview == null)
                _bodyPreview = ByteArrayPool.Rent(LoggingInterceptor.MaxBodyPreviewBytes);

            var remaining = LoggingInterceptor.MaxBodyPreviewBytes - _bodyPreviewLength;
            if (remaining > 0)
            {
                var copyLength = Math.Min(remaining, chunk.Length);
                chunk.Slice(0, copyLength).CopyTo(_bodyPreview.AsSpan(_bodyPreviewLength, copyLength));
                _bodyPreviewLength += copyLength;
                _bodyPreviewTruncated |= copyLength < chunk.Length;
            }
            else
            {
                _bodyPreviewTruncated = true;
            }
        }

        private void CompleteLogging(RequestContext context, Exception error = null)
        {
            if (Interlocked.Exchange(ref _completionLogged, 1) != 0)
                return;

            try
            {
                if (error == null)
                {
                    // The completion line carries the elapsed time: Standard and above (#1049).
                    if (_logLevel >= LoggingInterceptor.LogLevel.Standard)
                        LogCompletion(context);
                }
                else
                {
                    LogError(error, context);
                }
            }
            finally
            {
                ReturnBodyPreviewBuffer();
            }
        }

        private void LogError(Exception error, RequestContext context)
        {
            var builder = new StringBuilder();
            builder.Append("X ")
                .Append(_request.Method)
                .Append(' ')
                .Append(_displayUrl)
                .Append(" -> ERROR");

            // Minimal logs URL and status only; the elapsed time starts at Standard (#1049).
            if (_logLevel >= LoggingInterceptor.LogLevel.Standard)
            {
                var elapsed = context.Elapsed - _started;
                if (elapsed < TimeSpan.Zero)
                    elapsed = TimeSpan.Zero;

                builder.Append(" (")
                    .Append(elapsed.TotalMilliseconds.ToString("F0"))
                    .Append("ms)");
            }

            builder.Append("\n  ");
            LoggingInterceptor.AppendEscaped(
                builder,
                error != null
                    ? _redactionPolicy.RedactText(error.Message) ?? "Unknown error"
                    : "Unknown error");

            _log("[TurboHTTP][ERROR] " + builder);
        }

        private string GetLogPrefix()
        {
            if (_statusCode == 0 || (_statusCode >= 200 && _statusCode < 300))
                return "[TurboHTTP] ";

            return "[TurboHTTP][WARN] ";
        }

        private void ReturnBodyPreviewBuffer()
        {
            if (_bodyPreview == null)
                return;

            ByteArrayPool.Return(_bodyPreview, clearArray: true);
            _bodyPreview = null;
            _bodyPreviewLength = 0;
            _bodyPreviewTruncated = false;
        }
    }
}
