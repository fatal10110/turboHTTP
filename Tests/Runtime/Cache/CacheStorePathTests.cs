using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Cache;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Cache
{
    /// <summary>
    /// The body path of a response through <see cref="CacheStoringHandler"/> (#492): untouched when the header
    /// fields rule storing out, collected into one exact-size array when its length is known.
    /// </summary>
    [TestFixture]
    public sealed class CacheStorePathTests
    {
        private const string LengthMismatch = "body length differs from Content-Length";
        private const string UnvariedKeySuffix = "|~";
        private List<string> _messages;

        [SetUp]
        public void SetUp()
        {
            _messages = new List<string>();
            TurboDiagnostics.SetSink(message =>
            {
                lock (_messages)
                    _messages.Add(message);
            });
        }

        [TearDown]
        public void TearDown()
        {
            TurboDiagnostics.ResetSink();
        }

        [TestCase(null, false)]
        [TestCase(null, true)]
        [TestCase("no-store", false)]
        [TestCase("no-store", true)]
        public void NotStorable_ConsumerReceivesTheTransportBody(string cacheControl, bool buffered)
        {
            AssertAsync.Run(async () =>
            {
                var body = Body(7, buffered, "pay", "load");
                var result = await SendAsync(cacheControl, body);

                Assert.AreSame(body, result.Consumer.Body, "A response that is never stored was wrapped.");
                Assert.AreEqual("payload", result.Consumer.Text);
                Assert.AreEqual(1, body.DisposeAsyncCount);
                Assert.IsNull(result.Entry);
            });
        }

        [Test]
        public void AnnouncedLengthAboveLimit_ConsumerReceivesTheTransportBody()
        {
            AssertAsync.Run(async () =>
            {
                var body = Body(long.MaxValue, false, "payload");
                var result = await SendAsync("max-age=60", body);

                Assert.AreSame(body, result.Consumer.Body);
                Assert.AreEqual("payload", result.Consumer.Text);
                Assert.IsNull(result.Entry);
            });
        }

        [TestCase(7L, false)]
        [TestCase(7L, true)]
        [TestCase(null, false)]
        public void Storable_EntryOwnsAnExactSizeBody(long? length, bool buffered)
        {
            AssertAsync.Run(async () =>
            {
                var result = await SendAsync("max-age=60", new LengthOverride(Body(7, buffered, "pay", "load"), length));

                Assert.AreEqual("payload", result.Consumer.Text);
                Assert.AreEqual("payload", Encoding.ASCII.GetString(result.Entry.Body.ToArray()));
                Assert.IsTrue(MemoryMarshal.TryGetArray(result.Entry.Body, out var array));
                Assert.AreEqual(7, array.Array.Length);
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Storable_EmptyBody_IsStored(bool buffered)
        {
            AssertAsync.Run(async () =>
            {
                var result = await SendAsync("max-age=60", Body(0, buffered, ""));

                Assert.IsNotNull(result.Entry);
                Assert.AreEqual(0, result.Entry.Body.Length);
            });
        }

        // RFC 9111 section 3.3: neither body is the complete response its Content-Length announced.
        [TestCase(5L, TestName = "BodyLongerThanAnnounced_IsDeliveredAndNotStored")]
        [TestCase(3L, TestName = "BodyLongerThanAnnounced_AtChunkBoundary_IsDeliveredAndNotStored")]
        [TestCase(0L, TestName = "BodyAnnouncedEmpty_IsDeliveredAndNotStored")]
        [TestCase(9L, TestName = "BodyShorterThanAnnounced_IsDeliveredAndNotStored")]
        public void WrongAnnouncedLength(long announced)
        {
            AssertAsync.Run(async () =>
            {
                var result = await SendAsync("max-age=60", Body(announced, false, "pay", "load"));

                Assert.AreEqual("payload", result.Consumer.Text);
                Assert.IsNull(result.Entry);
                lock (_messages)
                    Assert.That(_messages, Has.Exactly(1).Contains(LengthMismatch));
            });
        }

        [Test]
        public void BufferedBody_IsCopiedBeforeTheConsumerCanReuseItsMemory()
        {
            AssertAsync.Run(async () =>
            {
                var memory = Encoding.ASCII.GetBytes("payload");
                var consumer = new CacheStorePathConsumer { AfterDispose = () => Array.Clear(memory, 0, memory.Length) };
                var result = await SendAsync(
                    "max-age=60",
                    new BufferedResponseBodySource(memory),
                    consumer);

                Assert.AreEqual("payload", result.Consumer.Text);
                Assert.AreEqual("payload", Encoding.ASCII.GetString(result.Entry.Body.ToArray()));
            });
        }

        [Test]
        public void ExactAccumulator_HandsOverTheArrayItFilled()
        {
            using var accumulator = new ExactLengthStreamingCacheAccumulator(7);
            accumulator.Write(Encoding.ASCII.GetBytes("pay"));
            Assert.Throws<InvalidOperationException>(() => accumulator.DetachBuffer(), "The body is incomplete.");
            accumulator.Write(Encoding.ASCII.GetBytes("load"));
            Assert.Throws<InvalidOperationException>(() => accumulator.Write(new byte[1]));

            var body = accumulator.DetachBuffer();
            Assert.IsTrue(MemoryMarshal.TryGetArray(body.ToEntryBody(), out var first));
            Assert.IsTrue(MemoryMarshal.TryGetArray(body.ToEntryBody(), out var second));
            Assert.AreSame(first.Array, second.Array, "The entry body is the collected array, not a copy of it.");
            Assert.AreEqual("payload", Encoding.ASCII.GetString(first.Array));
        }

        [TestCase(0L, true)]
        [TestCase(8388608L, true)]
        [TestCase(null, false)]
        [TestCase(-1L, false)]
        [TestCase(2147483647L, false)]
        [TestCase(4294967303L, false)]
        public void AccumulatorKind_FollowsTheAnnouncedLength(long? length, bool exact)
        {
            using var cache = new CacheInterceptor(new CachePolicy { Storage = new MemoryCacheStorage() });
            using var accumulator = cache.CreateStreamingAccumulator(length);

            Assert.AreEqual(exact, accumulator is ExactLengthStreamingCacheAccumulator);
        }

        private static async Task<Result> SendAsync(
            string cacheControl,
            IResponseBodySource body,
            CacheStorePathConsumer consumer = null)
        {
            var storage = new MemoryCacheStorage();
            using var cache = new CacheInterceptor(new CachePolicy { Storage = storage });
            var headers = new HttpHeaders();
            if (cacheControl != null)
                headers.Set("Cache-Control", cacheControl);
            var uri = new Uri("https://example.test/store-path");
            var request = new UHttpRequest(HttpMethod.GET, uri);
            var context = new RequestContext(request);
            var baseKey = "GET " + CacheInterceptor.NormalizeUri(uri);
            consumer = consumer ?? new CacheStorePathConsumer();
            var handler = new CacheStoringHandler(consumer, cache, request, baseKey);

            handler.OnRequestStart(request, context);
            await handler.OnResponseStartAsync(200, headers, body, context);
            CacheStorePathConsumer.WaitForStores(cache);

            // The key of a response without Vary; the count shows that nothing is stored under another key.
            var entry = await storage.GetAsync(baseKey + UnvariedKeySuffix);
            Assert.AreEqual(entry == null ? 0 : 1, await storage.GetCountAsync());
            return new Result { Consumer = consumer, Entry = entry };
        }

        private static MockResponseBodySource Body(long? length, bool buffered, params string[] chunks)
        {
            var memory = new List<ReadOnlyMemory<byte>>();
            foreach (var chunk in chunks)
                memory.Add(Encoding.ASCII.GetBytes(chunk));

            return new MockResponseBodySource(memory, length, HttpHeaders.Empty, buffered);
        }

        private sealed class Result
        {
            internal CacheStorePathConsumer Consumer { get; set; }

            internal CacheEntry Entry { get; set; }
        }

        /// <summary>A source whose length is unknown (chunked) although the mock knows it.</summary>
        private sealed class LengthOverride : IResponseBodySource
        {
            private readonly IResponseBodySource _inner;

            internal LengthOverride(IResponseBodySource inner, long? length)
            {
                _inner = inner;
                Length = length;
            }

            public long? Length { get; }

            public bool TryGetBufferedData(out ReadOnlyMemory<byte> data) => _inner.TryGetBufferedData(out data);

            public bool TryDetachBufferedBody(out DetachedBufferedBody body) => _inner.TryDetachBufferedBody(out body);

            public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct) => _inner.ReadAsync(destination, ct);

            public ValueTask DrainAsync(CancellationToken ct) => _inner.DrainAsync(ct);

            public void Abort() => _inner.Abort();

            public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct) => _inner.GetTrailersAsync(ct);

            public ValueTask DisposeAsync() => _inner.DisposeAsync();
        }
    }
}
