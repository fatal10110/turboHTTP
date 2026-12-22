using System;
using System.Collections.Generic;
using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// A copy of a request owns its headers and metadata although each is copied only once (#569). The
    /// allocation side is in <c>UHttpRequestCopyAllocationTests</c>.
    /// </summary>
    [TestFixture]
    public class UHttpRequestCopyIndependenceTests
    {
        private static UHttpRequest Copy(UHttpRequest request, bool derived)
        {
            return derived ? request.CreateDerived() : request.Clone();
        }

        private static UHttpRequest CreateRequest()
        {
            return new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/copy"))
                .WithHeader("X-Shared", "one")
                .WithMetadata("key", "one");
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ChangingTheCopy_LeavesTheRequestUnchanged(bool derived)
        {
            using var request = CreateRequest();
            using var copy = Copy(request, derived);

            copy.Headers.Add("X-Shared", "two");
            copy.WithHeader("X-New", "1").WithMetadata("key", "two").WithMetadata("new", 1);

            CollectionAssert.AreEqual(new[] { "one" }, request.Headers.GetValues("X-Shared"));
            Assert.IsFalse(request.Headers.Contains("X-New"));
            Assert.AreEqual("one", request.Metadata["key"]);
            Assert.IsFalse(request.Metadata.ContainsKey("new"));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ChangingTheRequest_LeavesTheCopyUnchanged(bool derived)
        {
            using var request = CreateRequest();
            using var copy = Copy(request, derived);

            request.Headers.Add("X-Shared", "two");
            request.WithHeader("X-New", "1").WithMetadata("key", "two").WithMetadata("new", 1);

            CollectionAssert.AreEqual(new[] { "one" }, copy.Headers.GetValues("X-Shared"));
            Assert.IsFalse(copy.Headers.Contains("X-New"));
            Assert.AreEqual("one", copy.Metadata["key"]);
            Assert.IsFalse(copy.Metadata.ContainsKey("new"));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Copy_StillValidatesItsHeadersAsRequestFields(bool derived)
        {
            using var request = CreateRequest();
            using var copy = Copy(request, derived);

            Assert.Throws<ArgumentException>(() => copy.Headers.Set("X-Bad", "a\r\nb"));
        }

        [Test]
        public void PublicConstructor_CopiesTheHeadersAndMetadataItIsGiven()
        {
            var headers = new HttpHeaders();
            headers.Set("X-Shared", "one");
            var metadata = new Dictionary<string, object> { ["key"] = "one" };
            using var request = new UHttpRequest(
                HttpMethod.GET, new Uri("https://example.test/copy"), headers, metadata: metadata);

            headers.Set("X-Shared", "two");
            metadata["key"] = "two";

            Assert.AreEqual("one", request.Headers.Get("X-Shared"));
            Assert.AreEqual("one", request.Metadata["key"]);
        }

        [Test]
        public void InternalDerivation_CopiesTheHeadersAndMetadataItIsGiven()
        {
            var headers = new HttpHeaders();
            headers.Set("X-Shared", "one");
            var metadata = new Dictionary<string, object> { ["key"] = "one" };
            using var request = UHttpRequest.CreateDerived(
                HttpMethod.GET,
                new Uri("https://example.test/copy"),
                headers,
                content: null,
                ownsContent: true,
                TimeSpan.FromSeconds(1),
                metadata);

            headers.Set("X-Shared", "two");
            metadata["key"] = "two";

            Assert.AreEqual("one", request.Headers.Get("X-Shared"));
            Assert.AreEqual("one", request.Metadata["key"]);
        }
    }
}
