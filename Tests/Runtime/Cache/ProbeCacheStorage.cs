using System;
using System.Globalization;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Cache;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Cache
{
    /// <summary>
    /// A storage like one on disk (#1346): metadata reads leave the body out, whole-entry reads are counted, and one-shot
    /// hooks run another operation to completion at a chosen point, which makes an interleaving deterministic.
    /// </summary>
    internal sealed class ProbeCacheStorage : ICacheStorage, ICacheMetadataStorage
    {
        private readonly MemoryCacheStorage _inner = new MemoryCacheStorage();
        private int _metadataReads;
        private int _bodyReads;
        private int _replaceAttempts;
        private Func<Task> _beforeBodyRead;
        private Func<Task> _beforeReplace;

        internal int MetadataReads => Volatile.Read(ref _metadataReads);

        /// <summary>Whole-entry reads of responses; those of a variant record, which is its body, are not counted.</summary>
        internal int BodyReads => Volatile.Read(ref _bodyReads);

        internal int ReplaceAttempts => Volatile.Read(ref _replaceAttempts);

        /// <summary>The key of the response stored last; a test removes it the way a storage evicts an entry.</summary>
        internal string LastStoredKey { get; private set; }

        internal bool RefuseReplacements { get; set; }

        internal bool FailReplacements { get; set; }

        /// <summary>Runs once, before the next whole-entry read of a response.</summary>
        internal Func<Task> BeforeBodyRead
        {
            set => Volatile.Write(ref _beforeBodyRead, value);
        }

        /// <summary>Runs once, before the next replacement of a variant record.</summary>
        internal Func<Task> BeforeReplace
        {
            set => Volatile.Write(ref _beforeReplace, value);
        }

        internal bool BeforeReplaceRan => Volatile.Read(ref _beforeReplace) == null;

        public async Task<CacheEntry> GetAsync(string key, CancellationToken cancellationToken = default)
        {
            if (!CacheInterceptor.IsVariantRecordKey(key))
            {
                Interlocked.Increment(ref _bodyReads);
                var hook = Interlocked.Exchange(ref _beforeBodyRead, null);
                if (hook != null)
                    await hook();
            }

            return await _inner.GetAsync(key, cancellationToken);
        }

        public async Task<CacheEntry> GetMetadataAsync(string key, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _metadataReads);
            var entry = await _inner.GetAsync(key, cancellationToken);
            return entry?.WithoutBody(entry.BodyLength);
        }

        public async Task<bool> TryReplaceAsync(
            string key,
            CacheEntry expected,
            CacheEntry replacement,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _replaceAttempts);
            var hook = Interlocked.Exchange(ref _beforeReplace, null);
            if (hook != null)
                await hook();
            if (FailReplacements)
                throw new InvalidOperationException("Injected replacement fault.");

            return !RefuseReplacements && await _inner.TryReplaceAsync(key, expected, replacement, cancellationToken);
        }

        public Task SetAsync(string key, CacheEntry entry, CancellationToken cancellationToken = default)
        {
            LastStoredKey = key;
            return _inner.SetAsync(key, entry, cancellationToken);
        }

        public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
            => _inner.RemoveAsync(key, cancellationToken);

        public Task ClearAsync(CancellationToken cancellationToken = default)
            => _inner.ClearAsync(cancellationToken);

        public Task<int> GetCountAsync(CancellationToken cancellationToken = default)
            => _inner.GetCountAsync(cancellationToken);

        public Task<long> GetSizeAsync(CancellationToken cancellationToken = default)
            => _inner.GetSizeAsync(cancellationToken);
    }

    /// <summary>
    /// An origin whose nth answer has the body "v{n}:{Accept-Encoding}", X-Version {n} and the ETag "v{n}". A conditional
    /// request gets a 304 while <see cref="NotModified"/> is set; an unsafe method gets a 204.
    /// </summary>
    internal sealed class ProbeOrigin
    {
        private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(10);
        private int _answers;

        internal ProbeOrigin()
        {
            Transport = new MockTransport((request, context, cancellationToken) => Task.FromResult(Answer(request)));
        }

        internal MockTransport Transport { get; }

        internal string CacheControl { get; set; } = "max-age=600";

        internal string Vary { get; set; } = "Accept-Encoding";

        internal bool NotModified { get; set; }

        internal CacheInterceptor CreateCache(ICacheStorage storage, int variantIndexCapacity = 0)
        {
            return new CacheInterceptor(new CachePolicy { Storage = storage, VariantIndexCapacity = variantIndexCapacity });
        }

        /// <summary>Sends one request through <paramref name="cache"/> and waits until its stores and removals are done.</summary>
        internal async Task<UHttpResponse> SendAsync(
            CacheInterceptor cache,
            HttpMethod method,
            string acceptEncoding = null,
            string path = "resource")
        {
            var request = new UHttpRequest(method, new Uri("https://example.test/" + path));
            if (acceptEncoding != null)
                request.Headers.Set("Accept-Encoding", acceptEncoding);

            var response = await new TestInterceptorPipeline(new[] { cache }, Transport)
                .ExecuteAsync(request, new RequestContext(request));
            var deadline = DateTime.UtcNow + DrainTimeout;
            while (cache.PendingMutationCount != 0)
            {
                if (DateTime.UtcNow > deadline)
                    Assert.Fail("Background cache mutations did not drain.");
                await Task.Yield();
            }

            return response;
        }

        internal async Task<string> GetAsync(CacheInterceptor cache, string acceptEncoding = null, string path = "resource")
        {
            var response = await SendAsync(cache, HttpMethod.GET, acceptEncoding, path);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            var body = response.GetBodyAsString();
            StringAssert.StartsWith(
                "v" + response.Headers.Get("X-Version") + ":", body, "A body was served with the fields of another entry.");
            return body;
        }

        private UHttpResponse Answer(UHttpRequest request)
        {
            var headers = new HttpHeaders();
            if (request.Method != HttpMethod.GET)
                return new UHttpResponse(HttpStatusCode.NoContent, headers, Array.Empty<byte>(), TimeSpan.Zero, request);
            if (NotModified && request.Headers.Contains("If-None-Match"))
                return new UHttpResponse(HttpStatusCode.NotModified, headers, Array.Empty<byte>(), TimeSpan.Zero, request);

            var version = Interlocked.Increment(ref _answers).ToString(CultureInfo.InvariantCulture);
            headers.Set("Cache-Control", CacheControl);
            if (Vary != null)
                headers.Set("Vary", Vary);
            headers.Set("ETag", "\"v" + version + "\"");
            headers.Set("X-Version", version);
            var body = Encoding.UTF8.GetBytes("v" + version + ":" + request.Headers.Get("Accept-Encoding"));
            return new UHttpResponse(HttpStatusCode.OK, headers, body, TimeSpan.Zero, request);
        }
    }
}
