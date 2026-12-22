using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.PublicApi
{
    // Helpers for tests that see what a customer sees: this assembly has no InternalsVisibleTo grant, so
    // nothing here (or in the tests) may need one. TurboHTTP.Tests.Runtime is referenced only for AssertAsync.

    /// <summary>A pooled buffer whose next renter writes at once, so a read after the release is visible.</summary>
    internal sealed class ProbeMemoryOwner : IMemoryOwner<byte>
    {
        internal const byte Released = 0xEE;

        private readonly byte[] _buffer;
        private readonly TaskCompletionSource<bool> _releasedSignal = Gate.Create();
        private int _disposeCount;

        internal ProbeMemoryOwner(int length, byte fill)
        {
            _buffer = new byte[length];
            _buffer.AsSpan().Fill(fill);
        }

        public Memory<byte> Memory => _buffer;
        internal int DisposeCount => Volatile.Read(ref _disposeCount);
        internal Task ReleasedTask => _releasedSignal.Task;

        public void Dispose()
        {
            _buffer.AsSpan().Fill(Released);
            Interlocked.Increment(ref _disposeCount);
            _releasedSignal.TrySetResult(true);
        }
    }

    internal static class Gate
    {
        internal static TaskCompletionSource<bool> Create() =>
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>A response body of <c>totalBytes</c> that counts how it is used.</summary>
    internal class ProbeResponseBody : IResponseBodySource
    {
        private readonly long _totalBytes;
        private int _abortCount;
        private int _disposeCount;

        internal ProbeResponseBody(long totalBytes = 0, long? declaredLength = null)
        {
            _totalBytes = totalBytes;
            Length = declaredLength;
        }

        internal long BytesRead { get; private set; }
        internal int AbortCount => Volatile.Read(ref _abortCount);
        internal int DisposeCount => Volatile.Read(ref _disposeCount);
        internal bool WasTouched => BytesRead != 0 || AbortCount != 0 || DisposeCount != 0;

        public long? Length { get; }

        public bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
        {
            data = default;
            return false;
        }

        public virtual bool TryDetachBufferedBody(out DetachedBufferedBody body)
        {
            body = default;
            return false;
        }

        public virtual ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var read = (int)Math.Min(destination.Length, _totalBytes - BytesRead);
            BytesRead += read;
            return new ValueTask<int>(read);
        }

        public async ValueTask DrainAsync(CancellationToken ct)
        {
            var buffer = new byte[4096];
            while (await ReadAsync(buffer, ct).ConfigureAwait(false) > 0)
            {
            }
        }

        public virtual void Abort() => Interlocked.Increment(ref _abortCount);

        public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct) =>
            new ValueTask<HttpHeaders>(HttpHeaders.Empty);

        public virtual ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            return default;
        }
    }

    internal sealed class LambdaTransport : IHttpTransport
    {
        private readonly DispatchFunc _dispatch;

        internal LambdaTransport(DispatchFunc dispatch) => _dispatch = dispatch;

        public Task DispatchAsync(
            UHttpRequest request, IHttpHandler handler, RequestContext context, CancellationToken cancellationToken) =>
            _dispatch(request, handler, context, cancellationToken);

        public void Dispose()
        {
        }
    }

    internal delegate Task InterceptFunc(
        DispatchFunc next, UHttpRequest request, IHttpHandler handler, RequestContext context, CancellationToken ct);

    internal sealed class LambdaInterceptor : IHttpInterceptor
    {
        private readonly InterceptFunc _intercept;

        internal LambdaInterceptor(InterceptFunc intercept) => _intercept = intercept;

        public DispatchFunc Wrap(DispatchFunc next) =>
            (request, handler, context, ct) => _intercept(next, request, handler, context, ct);
    }

    /// <summary>Forwards every callback, optionally reporting another request as the one that started.</summary>
    internal class ForwardingHandler : IHttpHandler
    {
        private readonly IHttpHandler _inner;
        private readonly UHttpRequest _reportedRequest;

        internal ForwardingHandler(IHttpHandler inner, UHttpRequest reportedRequest = null)
        {
            _inner = inner;
            _reportedRequest = reportedRequest;
        }

        public virtual void OnRequestStart(UHttpRequest request, RequestContext context) =>
            _inner.OnRequestStart(_reportedRequest ?? request, context);

        public virtual ValueTask OnResponseStartAsync(
            int statusCode, HttpHeaders headers, IResponseBodySource body, RequestContext context) =>
            _inner.OnResponseStartAsync(statusCode, headers, body, context);

        public virtual void OnResponseError(UHttpException error, RequestContext context) =>
            _inner.OnResponseError(error, context);
    }

    internal sealed class NullHandler : IHttpHandler
    {
        public void OnRequestStart(UHttpRequest request, RequestContext context)
        {
        }

        public ValueTask OnResponseStartAsync(
            int statusCode, HttpHeaders headers, IResponseBodySource body, RequestContext context) => default;

        public void OnResponseError(UHttpException error, RequestContext context)
        {
        }
    }

    internal static class PublicApiClient
    {
        internal const string Url = "https://example.test/items";

        internal static UHttpClient Create(DispatchFunc transport, params InterceptFunc[] interceptors)
        {
            var options = new UHttpClientOptions
            {
                Transport = new LambdaTransport(transport),
                DisposeTransport = true
            };
            foreach (var interceptor in interceptors)
                options.Interceptors.Add(new LambdaInterceptor(interceptor));
            return new UHttpClient(options);
        }

        /// <summary>True when the request body is <paramref name="length"/> bytes of <paramref name="fill"/>.</summary>
        internal static bool HasBody(UHttpRequest request, int length, byte fill)
        {
            Assert.IsTrue(request.TryGetBufferedContent(out var data));
            return IsFilledWith(data.Span, length, fill);
        }

        internal static bool IsFilledWith(ReadOnlySpan<byte> data, int length, byte fill)
        {
            if (data.Length != length)
                return false;
            foreach (var value in data)
            {
                if (value != fill)
                    return false;
            }

            return true;
        }
    }
}
