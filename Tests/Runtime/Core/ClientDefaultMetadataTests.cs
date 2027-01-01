using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #120: the requests of a client share one dictionary with the client's policy metadata until one of them needs
    /// its own. The sharing never shows: no change to a request, and nothing done to the dictionary
    /// <see cref="UHttpRequest.Metadata"/> returns, reaches another request or the client.
    /// </summary>
    [TestFixture]
    public class ClientDefaultMetadataTests
    {
        [Test]
        public void NewRequests_ShareTheDefaults_UntilOneChangesItsMetadata()
        {
            using var client = CreateClient();
            using var first = client.Get("https://a-120.example/");
            using var second = client.Get("https://b-120.example/");
            Assert.AreSame(first.MetadataView, second.MetadataView);
            var defaults = Snapshot(second);

            first.WithMetadata("key", "value");

            Assert.AreNotSame(first.MetadataView, second.MetadataView);
            Assert.AreEqual("value", first.MetadataView["key"]);
            CollectionAssert.AreEqual(defaults, Snapshot(second));
            using var third = client.Get("https://c-120.example/");
            CollectionAssert.AreEqual(defaults, Snapshot(third));
        }

        [Test]
        public void TheDefaults_AreTheClientPolicy()
        {
            using var client = CreateClient();
            using var request = client.Get("https://a-120.example/");

            CollectionAssert.AreEquivalent(
                new[]
                {
                    RequestMetadataKeys.FollowRedirects,
                    RequestMetadataKeys.MaxRedirects,
                    RequestMetadataKeys.AllowCleartext,
                    RequestMetadataKeys.ClientProxyPolicy,
                },
                request.MetadataView.Keys);
            Assert.AreEqual(false, request.MetadataView[RequestMetadataKeys.AllowCleartext]);
            CollectionAssert.AreEqual(Snapshot(request), request.Metadata.ToArray(), "same entries, same order");
        }

        [Test]
        public void WritingThroughAMetadataCast_NeverReachesTheClientPolicy()
        {
            using var client = CreateClient();
            using var request = client.Get("https://a-120.example/");

            ((IDictionary<string, object>)request.Metadata)[RequestMetadataKeys.AllowCleartext] = true;

            using var next = client.Get("https://b-120.example/");
            Assert.AreEqual(false, next.MetadataView[RequestMetadataKeys.AllowCleartext]);
            Assert.AreEqual(false, next.Metadata[RequestMetadataKeys.AllowCleartext]);
        }

        [Test]
        public void Metadata_ReadBeforeAChange_ShowsTheChange()
        {
            using var client = CreateClient();
            using var request = client.Get("https://a-120.example/");
            var metadata = request.Metadata;

            request.WithMetadata("key", "value").WithTimeout(TimeSpan.FromSeconds(5));

            Assert.AreSame(metadata, request.Metadata);
            Assert.AreEqual("value", metadata["key"]);
            Assert.AreEqual(true, metadata[RequestMetadataKeys.ExplicitTimeout]);
        }

        [Test]
        public void ReplacingTheMetadata_KeepsTheSharedDefaults()
        {
            using var client = CreateClient();
            using var request = client.Get("https://a-120.example/");
            using var other = client.Get("https://b-120.example/");
            var defaults = Snapshot(other);

            request.WithMetadata(new Dictionary<string, object> { [RequestMetadataKeys.AllowCleartext] = true });

            Assert.AreEqual(true, request.Metadata[RequestMetadataKeys.AllowCleartext]);
            Assert.AreEqual(3, request.Metadata[RequestMetadataKeys.MaxRedirects], "the client policy is restored");
            CollectionAssert.AreEqual(defaults, Snapshot(other));

            request.WithMetadata((IReadOnlyDictionary<string, object>)null);
            CollectionAssert.AreEquivalent(defaults, Snapshot(request));
        }

        [Test]
        public void Copies_HaveTheDefaults_AndChangeAlone()
        {
            using var client = CreateClient();
            using var request = client.Get("https://a-120.example/");
            using var derived = request.CreateDerived();
            using var clone = request.Clone();
            var defaults = Snapshot(request);
            CollectionAssert.AreEqual(defaults, Snapshot(derived));
            CollectionAssert.AreEqual(defaults, Snapshot(clone));

            derived.WithMetadata("derived", 1);
            clone.WithMetadata("clone", 1);

            CollectionAssert.AreEqual(defaults, Snapshot(request));
            Assert.IsFalse(derived.Metadata.ContainsKey("clone"));
            Assert.IsFalse(clone.Metadata.ContainsKey("derived"));
        }

        [Test]
        public void Metadata_FirstReadOnSeveralThreads_IsOneDictionary()
        {
            const int threadCount = 4;
            using var client = CreateClient();
            for (var round = 0; round < 50; round++)
            {
                using var request = client.Get("https://a-120.example/");
                using var start = new Barrier(threadCount);
                var seen = new IReadOnlyDictionary<string, object>[threadCount];
                var threads = new Thread[threadCount];
                for (var i = 0; i < threadCount; i++)
                {
                    var index = i;
                    threads[i] = new Thread(() =>
                    {
                        start.SignalAndWait();
                        seen[index] = request.Metadata;
                    });
                    threads[i].Start();
                }

                foreach (var thread in threads)
                    thread.Join();
                foreach (var metadata in seen)
                    Assert.AreSame(request.Metadata, metadata);
            }
        }

        private static KeyValuePair<string, object>[] Snapshot(UHttpRequest request) => request.MetadataView.ToArray();

        private static UHttpClient CreateClient()
        {
            return new UHttpClient(new UHttpClientOptions
            {
                Transport = new MockTransport(),
                FollowRedirects = true,
                MaxRedirects = 3,
                AllowCleartext = false,
                Proxy = new ProxySettings { UseEnvironmentVariables = false },
            });
        }
    }
}
