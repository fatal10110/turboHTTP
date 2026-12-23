using System;
using System.Collections.Generic;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #565, #812: the client's policy metadata (boxed options, proxy policy) and the resolved environment
    /// proxy are built once per client; creating and dispatching a request allocates nothing for them.
    /// </summary>
    [TestFixture]
    public class ClientPolicyReuseTests
    {
        private static readonly string[] EnvNames =
            { "HTTPS_PROXY", "https_proxy", "HTTP_PROXY", "http_proxy", "NO_PROXY", "no_proxy" };

        private string[] _savedEnvironment;

        [SetUp]
        public void ClearProxyEnvironment()
        {
            _savedEnvironment = Array.ConvertAll(EnvNames, Environment.GetEnvironmentVariable);
            foreach (var name in EnvNames)
                Environment.SetEnvironmentVariable(name, null);
        }

        [TearDown]
        public void RestoreProxyEnvironment()
        {
            // Windows names are case-insensitive: clear every spelling before restoring one.
            foreach (var name in EnvNames)
                Environment.SetEnvironmentVariable(name, null);
            for (var i = 0; i < EnvNames.Length; i++)
            {
                if (_savedEnvironment[i] != null)
                    Environment.SetEnvironmentVariable(EnvNames[i], _savedEnvironment[i]);
            }
        }

        [Test]
        public void PolicyMetadata_IsTheSameInstanceForEveryRequest()
        {
            using var client = CreateClient(null);
            using var first = client.Get("http://a-565.example/x");
            using var second = client.Get("https://b-565.example/y");

            foreach (var key in new[]
                     {
                         RequestMetadataKeys.FollowRedirects,
                         RequestMetadataKeys.MaxRedirects,
                         RequestMetadataKeys.AllowCleartext,
                         RequestMetadataKeys.ClientProxyPolicy
                     })
            {
                Assert.IsNotNull(first.Metadata[key], key);
                Assert.AreSame(first.Metadata[key], second.Metadata[key], key);
            }

            Assert.AreEqual(false, first.Metadata[RequestMetadataKeys.FollowRedirects]);
            Assert.AreEqual(3, first.Metadata[RequestMetadataKeys.MaxRedirects]);
            Assert.AreEqual(true, first.Metadata[RequestMetadataKeys.AllowCleartext]);
        }

        [Test]
        public void EnvironmentProxy_IsResolvedOnce_AndStillDecidedPerTarget()
        {
            Environment.SetEnvironmentVariable("HTTP_PROXY", "http://plain-565.example:8080");
            Environment.SetEnvironmentVariable("HTTPS_PROXY", "http://user:pw@secure-565.example:8081");
            Environment.SetEnvironmentVariable("NO_PROXY", "direct-565.example, ports-565.example:8443");
            using var client = CreateClient(new ProxySettings { AllowPlaintextProxyAuth = true });

            var plain = Resolve(client, "http://a-565.example/");
            var secure = Resolve(client, "https://a-565.example/");

            // Later changes of the environment are not read.
            Environment.SetEnvironmentVariable("HTTP_PROXY", "http://later-565.example:1");
            Environment.SetEnvironmentVariable("HTTPS_PROXY", "socks5://later-565.example:1");
            Environment.SetEnvironmentVariable("NO_PROXY", "*");

            Assert.AreEqual("plain-565.example", plain.Address.Host);
            Assert.IsNull(plain.Credentials);
            Assert.AreEqual("secure-565.example", secure.Address.Host);
            Assert.AreEqual("user", secure.Credentials.UserName);
            Assert.AreEqual("pw", secure.Credentials.Password);
            Assert.AreSame(plain, Resolve(client, "http://b-565.example/"));
            Assert.AreSame(secure, Resolve(client, "https://b-565.example/"));
            Assert.IsNull(Resolve(client, "http://www.direct-565.example/"));
            Assert.IsNull(Resolve(client, "https://ports-565.example:8443/"));
            Assert.AreSame(secure, Resolve(client, "https://ports-565.example/"));
        }

        [Test]
        public void UnusableEnvironmentProxy_FailsOnlyTheTargetsThatWouldUseIt()
        {
            Environment.SetEnvironmentVariable("HTTP_PROXY", "http://plain-565.example:8080");
            Environment.SetEnvironmentVariable("HTTPS_PROXY", "socks5://secret-565.example:1080");
            Environment.SetEnvironmentVariable("NO_PROXY", "direct-565.example");
            using var client = CreateClient(null);

            Assert.AreEqual("plain-565.example", Resolve(client, "http://a-565.example/").Address.Host);
            Assert.IsNull(Resolve(client, "https://direct-565.example/"), "bypassed before the proxy is judged");

            var ex = Assert.Throws<UHttpException>(() => Resolve(client, "https://a-565.example/"));
            Assert.AreEqual(UHttpErrorType.InvalidRequest, ex.HttpError.Type);
            StringAssert.Contains("HTTPS_PROXY", ex.HttpError.Message);
            StringAssert.DoesNotContain("secret-565", ex.ToString());
        }

        [Test]
        public void PublicResolve_ReturnsItsOwnInstancePerCall()
        {
            // The result is mutable and belongs to the caller; only the client reuses its own.
            Environment.SetEnvironmentVariable("HTTP_PROXY", "http://plain-565.example:8080");
            var target = new Uri("http://a-565.example/");

            Assert.AreNotSame(
                ProxyEnvironmentResolver.Resolve(target, null),
                ProxyEnvironmentResolver.Resolve(target, null));
        }

#if NETCOREAPP
        // Exact per-thread byte counts exist only on .NET (Tools~/unit-tests); Unity's counter reads 0.

        [Test]
        public void ApplyingTheClientPolicy_AllocatesNothing([Values("none", "environment", "configured")] string proxy)
        {
            using var client = CreateClientFor(proxy);
            using var request = client.Get("http://api-565.example/x");

            // Clears the metadata and applies the client policy again, as CreateRequest does. The cleared
            // dictionary keeps its buckets, so only the policy itself is measured.
            Assert.AreEqual(0, ThreadAllocations.PerRun(() => request.WithMetadata(null)));
        }

        [Test]
        public void ResolvingTheProxyForADispatch_AllocatesNothing(
            [Values("none", "environment", "configured")] string proxy,
            [Values("http://api-565.example/x", "http://www.bypass-565.example/x")] string url)
        {
            using var client = CreateClientFor(proxy);
            using var request = client.Get(url);
            // A redirect hop: the metadata of one request on another target.
            using var hop = new UHttpRequest(HttpMethod.GET, new Uri("http://hop-565.example/z"));
            hop.WithMetadata(request.Metadata);

            Assert.AreEqual(0, ThreadAllocations.PerRun(() => RequestProxyResolver.ResolveForDispatch(request)), "request");
            Assert.AreEqual(0, ThreadAllocations.PerRun(() => RequestProxyResolver.ResolveForDispatch(hop)), "hop");
        }

        [Test]
        public void CreateRequest_AllocatesTheSameWithAndWithoutAProxy()
        {
            var bytes = new Dictionary<string, long>();
            foreach (var proxy in new[] { "none", "environment", "configured" })
            {
                using var client = CreateClientFor(proxy);
                bytes[proxy] = ThreadAllocations.PerRun(() => client.Get("http://api-565.example/x").Dispose());
                TestContext.WriteLine("CreateRequest, proxy " + proxy + ": " + bytes[proxy] + " bytes");
            }

            Assert.AreEqual(bytes["none"], bytes["environment"], "environment proxy");
            Assert.AreEqual(bytes["none"], bytes["configured"], "configured proxy");
        }

        private static UHttpClient CreateClientFor(string proxy)
        {
            var bypass = new[] { "10.0.0.0/8", "other-565.example:8443", " *.bypass-565.example " };
            if (proxy == "environment")
            {
                Environment.SetEnvironmentVariable("HTTP_PROXY", "http://proxy-565.example:8080");
                Environment.SetEnvironmentVariable("NO_PROXY", string.Join(",", bypass));
            }

            return CreateClient(proxy == "configured"
                ? new ProxySettings { Address = new Uri("http://proxy-565.example:8080"), BypassList = bypass }
                : null);
        }
#endif

        private static ProxySettings Resolve(UHttpClient client, string url)
        {
            using var request = client.Get(url);
            return RequestProxyResolver.ResolveForDispatch(request);
        }

        private static UHttpClient CreateClient(ProxySettings proxy)
        {
            return new UHttpClient(new UHttpClientOptions
            {
                Transport = new MockTransport(),
                DisposeTransport = true,
                FollowRedirects = false,
                MaxRedirects = 3,
                AllowCleartext = true,
                Proxy = proxy
            });
        }
    }
}
