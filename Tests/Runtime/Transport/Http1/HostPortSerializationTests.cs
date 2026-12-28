using System;
using System.IO;
using System.Text;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// The Host field of a request to an explicit port (RFC 9110 Section 7.2) is written in place (#120): the bytes are
    /// those of <see cref="HttpAuthority.FromUri"/>, which HTTP/2 sends as <c>:authority</c>, without its strings.
    /// </summary>
    [TestFixture]
    public sealed class HostPortSerializationTests
    {
        [TestCase("http://example.test/", "example.test")]
        [TestCase("http://example.test:80/", "example.test")]
        [TestCase("http://example.test:443/", "example.test:443")]
        [TestCase("https://example.test:80/", "example.test:80")]
        [TestCase("https://example.test:443/", "example.test")]
        [TestCase("http://example.test:65535/", "example.test:65535")]
        [TestCase("http://example.test:1/", "example.test:1")]
        [TestCase("http://[::1]:8080/", "[::1]:8080")]
        public void HostField_IsTheAuthorityOfTheUri(string url, string expected)
        {
            using var request = new UHttpRequest(HttpMethod.GET, new Uri(url));
            using var wire = new MemoryStream();
            Serialize(request, wire);

            var lines = Encoding.ASCII.GetString(wire.ToArray()).Split(new[] { "\r\n" }, StringSplitOptions.None);
            Assert.AreEqual("Host: " + expected, lines[1]);
            Assert.AreEqual(expected, HttpAuthority.FromUri(request.Uri), "one authority on both protocols");
        }

        [TestCase("other.test")]
        [TestCase("")]
        public void CallerHost_IsSentWithoutThePortOfTheUri(string host)
        {
            using var request = new UHttpRequest(HttpMethod.GET, new Uri("http://example.test:8080/"))
                .WithHeader("Host", host);
            using var wire = new MemoryStream();
            Serialize(request, wire);

            StringAssert.StartsWith("GET / HTTP/1.1\r\nHost: " + host + "\r\n", Encoding.ASCII.GetString(wire.ToArray()));
        }

#if NETCOREAPP
        [Test]
        public void ExplicitPort_AddsNoAllocation()
        {
            using var defaultPort = new UHttpRequest(HttpMethod.GET, new Uri("http://example.test/path"));
            using var explicitPort = new UHttpRequest(HttpMethod.GET, new Uri("http://example.test:8080/path"));

            long without = ThreadAllocations.PerRun(() => Serialize(defaultPort, Stream.Null));
            long with = ThreadAllocations.PerRun(() => Serialize(explicitPort, Stream.Null));

            TestContext.WriteLine("[#120][Allocation] serialize default port bytes=" + without + " explicit=" + with);
            Assert.AreEqual(0, with - without, "bytes an explicit port adds");
        }
#endif

        private static void Serialize(UHttpRequest request, Stream stream)
        {
            var write = Http11RequestSerializer.SerializeAsync(
                request, stream, CancellationToken.None, null, new StreamingOptions());
            // Not an Assert: a constraint allocates.
            if (!write.IsCompletedSuccessfully)
                throw new InvalidOperationException("The stream completes every write synchronously.");
        }
    }
}
