using System;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.ParallelRequests
{
    /// <summary>
    /// A client whose requests end when the test says so: <see cref="Respond"/>, <see cref="Fail"/>, or the
    /// cancel of the send's token. Each request is named by its path. An interceptor sees every send's token,
    /// so the test knows when a send was told to stop; with <c>ignoreCancellation</c> the transport is not told,
    /// which makes a response arrive after the cancel.
    /// </summary>
    internal sealed class ParallelTestServer : IDisposable
    {
        private readonly ConcurrentDictionary<string, Exchange> _exchanges = new ConcurrentDictionary<string, Exchange>();
        private int _startedCount;
        private int _inFlight;
        private int _peakInFlight;

        public ParallelTestServer(bool ignoreCancellation = false)
        {
            Client = new UHttpClient(new UHttpClientOptions
            {
                Transport = new MockTransport(HandleAsync),
                DisposeTransport = true,
                Interceptors = { new TokenInterceptor(this, ignoreCancellation) }
            });
        }

        public UHttpClient Client { get; }

        /// <summary>How many requests entered the pipeline.</summary>
        public int StartedCount => Volatile.Read(ref _startedCount);

        public int PeakInFlight => Volatile.Read(ref _peakInFlight);

        /// <summary>Runs in the pipeline, on the thread that starts the send, before the transport.</summary>
        public Action<string, CancellationToken> OnSend { get; set; }

        public UHttpRequest Get(string name) => Client.Get("https://parallel.test/" + name);

        public UHttpRequest[] Get(params string[] names) => Array.ConvertAll(names, Get);

        public Task Started(string name) => For(name).Started.Task;

        /// <summary>Completes when the token of the request's send is cancelled.</summary>
        public Task CancelSeen(string name) => For(name).CancelSeen.Task;

        public void Respond(string name, HttpStatusCode status = HttpStatusCode.OK) =>
            For(name).Outcome.TrySetResult(status);

        public UHttpException Fail(string name)
        {
            var error = new UHttpException(new UHttpError(UHttpErrorType.NetworkError, name + " failed"));
            Fail(name, error);
            return error;
        }

        public void Fail(string name, Exception error) => For(name).Outcome.TrySetException(error);

        /// <summary>
        /// Fails unless the send of <paramref name="request"/> has ended and its response, if it got one, was
        /// disposed: the client refuses, with <see cref="InvalidOperationException"/>, a request that is still being
        /// sent or that a response still references. The second send ends at once, with the outcome of the first.
        /// </summary>
        public async Task AssertReleasedAsync(UHttpRequest request)
        {
            OnSend = null;
            try
            {
                (await Client.SendBufferedAsync(request).ConfigureAwait(false)).Dispose();
            }
            catch (Exception ex) when (ex is UHttpException || ex is OperationCanceledException)
            {
                // The outcome of the first send was a failure or a cancel.
            }
        }

        public void Dispose() => Client.Dispose();

        private Exchange For(string name) => _exchanges.GetOrAdd(name, _ => new Exchange());

        private static string NameOf(UHttpRequest request) => request.Uri.AbsolutePath.Substring(1);

        private async Task<UHttpResponse> HandleAsync(
            UHttpRequest request, RequestContext context, CancellationToken cancellationToken)
        {
            var name = NameOf(request);
            var exchange = For(name);
            int inFlight = Interlocked.Increment(ref _inFlight);
            for (int peak = PeakInFlight; inFlight > peak; peak = PeakInFlight)
                Interlocked.CompareExchange(ref _peakInFlight, inFlight, peak);

            try
            {
                exchange.Started.TrySetResult(true);
                using (cancellationToken.Register(() => exchange.Outcome.TrySetCanceled(cancellationToken)))
                {
                    var status = await exchange.Outcome.Task.ConfigureAwait(false);
                    return new UHttpResponse(
                        status, new HttpHeaders(), Encoding.UTF8.GetBytes(name), TimeSpan.Zero, request);
                }
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        private static TaskCompletionSource<T> NewSource<T>() =>
            new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

        private sealed class Exchange
        {
            public readonly TaskCompletionSource<bool> Started = NewSource<bool>();
            public readonly TaskCompletionSource<bool> CancelSeen = NewSource<bool>();
            public readonly TaskCompletionSource<HttpStatusCode> Outcome = NewSource<HttpStatusCode>();
        }

        private sealed class TokenInterceptor : IHttpInterceptor
        {
            private readonly ParallelTestServer _server;
            private readonly bool _ignoreCancellation;

            public TokenInterceptor(ParallelTestServer server, bool ignoreCancellation)
            {
                _server = server;
                _ignoreCancellation = ignoreCancellation;
            }

            public DispatchFunc Wrap(DispatchFunc next)
            {
                return async (request, handler, context, cancellationToken) =>
                {
                    var name = NameOf(request);
                    Interlocked.Increment(ref _server._startedCount);
                    using (cancellationToken.Register(() => _server.For(name).CancelSeen.TrySetResult(true)))
                    {
                        _server.OnSend?.Invoke(name, cancellationToken);
                        await next(request, handler, context, _ignoreCancellation ? CancellationToken.None : cancellationToken)
                            .ConfigureAwait(false);
                    }
                };
            }
        }
    }
}
