using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Core
{
    // The buffered and streaming send paths, and the client policy applied to a request before it is sent.
    public sealed partial class UHttpClient
    {
        /// <summary>
        /// Send an HTTP request and collect the full buffered response.
        /// A request this client did not create (built with the public <see cref="UHttpRequest"/>
        /// constructor) is sent as a copy carrying this client's policy for everything the request does
        /// not set itself: <see cref="UHttpClientOptions.DefaultHeaders"/> it lacks, the cleartext, proxy
        /// and redirect metadata, and <see cref="UHttpClientOptions.DefaultTimeout"/> unless the request was
        /// given a timeout. The passed request is not modified.
        /// </summary>
        public async Task<UHttpResponse> SendBufferedAsync(
            UHttpRequest request,
            CancellationToken cancellationToken = default)
        {
            var pipeline = StartSend(request, out var sendRequest, out var context);
            UHttpResponse response = null;

            try
            {
                response = await BufferedDispatchBridge
                    .CollectResponseAsync(
                        pipeline,
                        sendRequest,
                        context,
                        cancellationToken,
                        _options.MaxBufferedResponseBodySize)
                    .ConfigureAwait(false);

                context.RecordEvent("RequestComplete");
                context.Stop();
                return response;
            }
            catch (Exception ex)
            {
                var mapped = FailSend(ex, response, context);
                if (mapped == null)
                    throw;

                throw mapped;
            }
            finally
            {
                EndSend(request, context, contextHandedToResponse: false);
            }
        }

        /// <summary>
        /// Send an HTTP request and return a streaming response wrapper.
        /// A request this client did not create gets this client's policy the same way as in
        /// <see cref="SendBufferedAsync"/>; the passed request is not modified.
        /// </summary>
        public async Task<UHttpStreamingResponse> SendStreamingAsync(
            UHttpRequest request,
            CancellationToken cancellationToken = default)
        {
            var pipeline = StartSend(request, out var sendRequest, out var context);
            UHttpStreamingResponse response = null;
            var contextHandedToResponse = false;

            try
            {
                response = await StreamingDispatchBridge
                    .CollectResponseAsync(pipeline, sendRequest, context, cancellationToken)
                    .ConfigureAwait(false);

                context.RecordEvent("RequestComplete");

                // The body is still in flight: handlers complete when it is disposed and read the
                // context then (elapsed time, request state). The response stops and clears the
                // context after its body source has been disposed (#70).
                response.AttachRequestRelease(context.CompleteAfterResponse);
                contextHandedToResponse = true;
                return response;
            }
            catch (Exception ex)
            {
                var mapped = FailSend(ex, response, context);
                if (mapped == null)
                    throw;

                throw mapped;
            }
            finally
            {
                EndSend(request, context, contextHandedToResponse);
            }
        }

        /// <summary>
        /// The prologue of every send: checks the client and the request, takes the request's send lease and
        /// starts the context. Returns the pipeline to dispatch to; once it has returned, the caller must end
        /// the send with <see cref="EndSend"/>.
        /// </summary>
        private DispatchFunc StartSend(UHttpRequest request, out UHttpRequest sendRequest, out RequestContext context)
        {
            if (request == null)
                throw new ArgumentNullException(nameof(request));

            ThrowIfDisposed();
            var pipeline = AcquirePipelineOrThrow();

            if (request.IsClientOwned && !request.IsOwnedBy(this))
            {
                throw new InvalidOperationException(
                    "Cannot send a client-created request through a different client than the one that created it. " +
                    "Use the client that created this request, or create a new request from this client.");
            }

            sendRequest = PrepareForSend(request);
            request.BeginSend();

            context = new RequestContext(sendRequest);
            context.RecordEvent("RequestStart");
            return pipeline;
        }

        /// <summary>
        /// The failure epilogue of every send: disposes a response that was already collected and closes the
        /// context's timeline. Returns null when <paramref name="ex"/> is already what the caller must see
        /// (rethrow it, which keeps its stack trace), otherwise the exception to throw instead.
        /// </summary>
        private static UHttpException FailSend(Exception ex, IDisposable response, RequestContext context)
        {
            response?.Dispose();
            var cancelled = ex is OperationCanceledException;
            context.RecordEvent(cancelled ? "RequestCancelled" : "RequestFailed");
            context.Stop();

            return cancelled || ex is UHttpException
                ? null
                : new UHttpException(new UHttpError(UHttpErrorType.Unknown, ex.Message, ex));
        }

        /// <summary>
        /// The end of every send: returns the request's send lease and clears the context, unless a streaming
        /// response now owns it (#70).
        /// </summary>
        private static void EndSend(UHttpRequest request, RequestContext context, bool contextHandedToResponse)
        {
            request.EndSend();
            if (!contextHandedToResponse)
                context.Clear();
        }

        // #561: the one read of _pipeline per send. Dispose nulls it after setting _disposed, so a send
        // that passed ThrowIfDisposed before Dispose landed fails here, before BeginSend and outside the
        // send's catch-all, with the same ObjectDisposedException, and never reaches the transport
        // without the interceptors. A non-null snapshot keeps the full chain for that send.
        private DispatchFunc AcquirePipelineOrThrow()
        {
            return _pipeline ?? throw new ObjectDisposedException(nameof(UHttpClient));
        }

        /// <summary>
        /// #564: the request the pipeline sees. A request this client created already carries the client
        /// policy (CreateRequest, and WithMetadata(dictionary) restores it). Any other request is sent as
        /// a copy with the policy merged in, so the caller's request is never mutated and stays free of a
        /// previous client's policy when sent through another client.
        /// </summary>
        private UHttpRequest PrepareForSend(UHttpRequest request)
        {
            if (request.IsClientOwned)
                return request;

            var copy = request.CreateClientPolicyCopy(_options.DefaultTimeout, _options.DefaultHeaders);
            ApplyDefaultMetadata(copy);
            return copy;
        }

        /// <summary>
        /// Adds the client's redirect, cleartext and proxy policy for every key the request does not set
        /// itself; values the request already carries are per-request overrides and win. The redirect keys
        /// are written only when the option was assigned explicitly, so an unset option leaves the
        /// redirect interceptor's constructor defaults in force (#806).
        /// </summary>
        internal void ApplyDefaultMetadata(UHttpRequest request)
        {
            AddDefaultMetadata(request.OwnMetadata());
        }

        /// <summary>
        /// What <see cref="ApplyDefaultMetadata"/> gives a request that sets nothing. Every request of this client
        /// shares it: read only.
        /// </summary>
        private Dictionary<string, object> GetDefaultRequestMetadata()
        {
            var shared = Volatile.Read(ref _defaultRequestMetadata);
            if (shared != null)
                return shared;

            shared = new Dictionary<string, object>();
            AddDefaultMetadata(shared);
            return Interlocked.CompareExchange(ref _defaultRequestMetadata, shared, null) ?? shared;
        }

        private void AddDefaultMetadata(Dictionary<string, object> metadata)
        {
            if (_followRedirectsMetadata != null && !metadata.ContainsKey(RequestMetadataKeys.FollowRedirects))
                metadata[RequestMetadataKeys.FollowRedirects] = _followRedirectsMetadata;
            if (_maxRedirectsMetadata != null && !metadata.ContainsKey(RequestMetadataKeys.MaxRedirects))
                metadata[RequestMetadataKeys.MaxRedirects] = _maxRedirectsMetadata;
            if (!metadata.ContainsKey(RequestMetadataKeys.AllowCleartext))
                metadata[RequestMetadataKeys.AllowCleartext] = _allowCleartextMetadata;

            if (!metadata.ContainsKey(RequestMetadataKeys.ProxyDisabled) &&
                !metadata.ContainsKey(RequestMetadataKeys.ProxySettings))
            {
                // #550: the client's proxy lives only in this internal policy, never under the public
                // ProxySettings key, so interceptors can neither read its credentials nor mutate the
                // client's settings for later requests. The dispatch resolves it for the URI actually sent
                // (RequestProxyResolver.ResolveForDispatch, #832), and that send also reports an unusable
                // environment proxy, so the request builder (Get, CreateRequest) never throws for it (#551).
                metadata[RequestMetadataKeys.ClientProxyPolicy] = GetProxyPolicy();
            }
        }

        private ClientProxyPolicy GetProxyPolicy()
        {
            var policy = Volatile.Read(ref _proxyPolicy);
            if (policy != null)
                return policy;

            policy = new ClientProxyPolicy(_options.Proxy);
            return Interlocked.CompareExchange(ref _proxyPolicy, policy, null) ?? policy;
        }
    }
}
