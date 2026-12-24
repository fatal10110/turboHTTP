using System.Net;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Testing
{
    /// <summary>Answers every request with one body and its Content-Type, Content-Encoding and Content-Length.</summary>
    internal sealed class CodedResponseTransport : IHttpTransport
    {
        private readonly string _contentType;
        private readonly string _contentEncoding;
        private readonly byte[] _body;
        private readonly bool _streamed;

        internal CodedResponseTransport(string contentType, string contentEncoding, byte[] body, bool streamed)
        {
            _contentType = contentType;
            _contentEncoding = contentEncoding;
            _body = body;
            _streamed = streamed;
        }

        public Task DispatchAsync(
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            CancellationToken cancellationToken = default)
        {
            handler.OnRequestStart(request, context);
            var headers = new HttpHeaders();
            headers.Set("Content-Type", _contentType);
            if (_contentEncoding != null)
                headers.Set("Content-Encoding", _contentEncoding);
            headers.Set("Content-Length", _body.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return handler.OnResponseStartAsync(
                (int)HttpStatusCode.OK,
                headers,
                new RecordReplayTestBodySource(_body, _streamed, chunkSize: 16 * 1024),
                context).AsTask();
        }

        public void Dispose()
        {
        }

        /// <summary>Disposes the body unread.</summary>
        internal sealed class DisposingHandler : IHttpHandler
        {
            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                return body.DisposeAsync();
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
            }
        }
    }
}
