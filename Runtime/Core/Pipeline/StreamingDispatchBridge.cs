using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Core
{
    internal static class StreamingDispatchBridge
    {
        internal static Task<UHttpStreamingResponse> CollectResponseAsync(
            DispatchFunc dispatch,
            UHttpRequest request,
            RequestContext context,
            CancellationToken cancellationToken)
        {
            DispatchCompletion.Prepare(dispatch, request, context, streaming: true);

            var collector = new StreamingResponseCaptureHandler(request, context, cancellationToken);
            DispatchCompletion.Run(dispatch, request, collector, context, cancellationToken);
            return collector.ResponseTask;
        }

        internal static Task<UHttpStreamingResponse> CollectResponseAsync(
            IHttpTransport transport,
            UHttpRequest request,
            RequestContext context,
            CancellationToken cancellationToken)
        {
            if (transport == null)
                throw new ArgumentNullException(nameof(transport));

            return CollectResponseAsync(transport.DispatchAsync, request, context, cancellationToken);
        }

        private sealed class StreamingResponseCaptureHandler : IDispatchCollector
        {
            private readonly TaskCompletionSource<UHttpStreamingResponse> _tcs =
                new TaskCompletionSource<UHttpStreamingResponse>(TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly CancellationToken _cancellationToken;
            private readonly RequestContext _context;
            private UHttpRequest _request;

            internal StreamingResponseCaptureHandler(
                UHttpRequest request,
                RequestContext context,
                CancellationToken cancellationToken)
            {
                _cancellationToken = cancellationToken;
                _request = request;
                _context = context ?? throw new ArgumentNullException(nameof(context));
            }

            internal Task<UHttpStreamingResponse> ResponseTask => _tcs.Task;

            public UHttpRequestBody HeldRequestBody { get; set; }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
                if (request != null)
                    _request = request;
            }

            public ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                if (body == null)
                    throw new ArgumentNullException(nameof(body));

                try
                {
                    UHttpStreamingResponse response = null;
                    bool retainedRequest = false;
                    bool attachedRequestRelease = false;
                    try
                    {
                        response = new UHttpStreamingResponse(
                            (HttpStatusCode)statusCode,
                            headers,
                            body,
                            _request,
                            _context);

                        if (_request.IsClientOwned)
                        {
                            _request.RetainForResponse();
                            retainedRequest = true;
                            response.AttachRequestRelease(_request.ReleaseResponseHold);
                            attachedRequestRelease = true;
                        }

                        if (!_tcs.TrySetResult(response))
                            response.Dispose();

                        response = null;
                    }
                    finally
                    {
                        if (response != null)
                            response.Dispose();
                        if (retainedRequest && !attachedRequestRelease)
                            _request.ReleaseResponseHold();
                    }
                }
                catch
                {
                    body.Abort();
                    throw;
                }

                return default;
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                _tcs.TrySetException(DispatchCompletion.ClassifyReportedError(error, _cancellationToken));
            }

            public void Fail(Exception ex)
            {
                _tcs.TrySetException(DispatchCompletion.ClassifyFailure(ex, _cancellationToken));
            }

            public void Cancel()
            {
                _tcs.TrySetCanceled();
            }

            public void EnsureCompleted()
            {
                if (_tcs.Task.IsCompleted)
                    return;

                _tcs.TrySetException(new InvalidOperationException(
                    "Pipeline completed without delivering a response."));
            }
        }
    }
}
