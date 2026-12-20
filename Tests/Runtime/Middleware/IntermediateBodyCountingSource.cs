using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// A body of <c>totalBytes</c> that counts what is read; <see cref="DrainAsync"/> reads to the end
    /// like the HTTP/1.1 transport's drain. Shared by the intermediate-body discard budget tests of
    /// redirects and rejected 401s (#1494).
    /// </summary>
    internal sealed class IntermediateBodyCountingSource : IResponseBodySource
    {
        internal const long LargeBodyBytes = 10L * 1024 * 1024;

        private readonly long _totalBytes;
        private readonly long? _declaredLength;

        internal IntermediateBodyCountingSource(long totalBytes, long? declaredLength)
        {
            _totalBytes = totalBytes;
            _declaredLength = declaredLength;
        }

        public long BytesRead { get; private set; }

        public int DrainAsyncCount { get; private set; }

        public int AbortCount { get; private set; }

        public int DisposeAsyncCount { get; private set; }

        public long? Length => _declaredLength;

        public bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
        {
            data = default;
            return false;
        }

        public bool TryDetachBufferedBody(out DetachedBufferedBody body)
        {
            body = default;
            return false;
        }

        public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Assert.AreEqual(0, AbortCount, "read after abort");
            var read = (int)Math.Min(destination.Length, _totalBytes - BytesRead);
            destination.Span.Slice(0, read).Fill(0x41);
            BytesRead += read;
            return new ValueTask<int>(read);
        }

        public async ValueTask DrainAsync(CancellationToken ct)
        {
            DrainAsyncCount++;
            var buffer = new byte[16 * 1024];
            while (await ReadAsync(buffer, ct).ConfigureAwait(false) > 0)
            {
            }
        }

        public void Abort()
        {
            AbortCount++;
        }

        public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct)
        {
            return new ValueTask<HttpHeaders>(HttpHeaders.Empty);
        }

        public ValueTask DisposeAsync()
        {
            DisposeAsyncCount++;
            return default;
        }
    }

    /// <summary>Records the final response a pipeline delivers and disposes its body.</summary>
    internal sealed class FinalResponseRecorder : IHttpHandler
    {
        public int StatusCode { get; private set; }

        public int ResponseCount { get; private set; }

        public UHttpException Error { get; private set; }

        public void OnRequestStart(UHttpRequest request, RequestContext context)
        {
        }

        public async ValueTask OnResponseStartAsync(
            int statusCode,
            HttpHeaders headers,
            IResponseBodySource body,
            RequestContext context)
        {
            StatusCode = statusCode;
            ResponseCount++;
            if (body != null)
                await body.DisposeAsync().ConfigureAwait(false);
        }

        public void OnResponseError(UHttpException error, RequestContext context)
        {
            Error = error;
        }
    }
}
