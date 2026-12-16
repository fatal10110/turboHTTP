using System;
using System.Net;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;
using TurboHTTP.Transport;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #1382: an explicit proxy address with user information is rejected without echoing it.
    /// #1089: proxy credentials that Basic cannot send (RFC 7617 section 2) are rejected.
    /// #551: an unusable environment proxy fails the send, not the request builder, and the
    /// environment is read once per client.
    /// </summary>
    [TestFixture]
    public class ProxyConfigValidationTests
    {
        private const string Secret = "addr-secret-1382";

        private static readonly string[] EnvNames =
            { "http_proxy", "HTTP_PROXY", "https_proxy", "HTTPS_PROXY", "no_proxy", "NO_PROXY" };

        // ---- #1382 ----

        [Test]
        public void Validate_AddressWithUserInfo_ThrowsWithoutEchoingIt()
        {
            var settings = new ProxySettings
            {
                Address = new Uri("http://addr-user:" + Secret + "@proxy-1382.example:3128"),
                AllowPlaintextProxyAuth = true
            };

            var ex = Assert.Throws<ArgumentException>(() => settings.Validate());

            Assert.AreEqual("Address", ex.ParamName);
            StringAssert.Contains("Credentials", ex.Message);
            StringAssert.Contains("AllowPlaintextProxyAuth", ex.Message);
            AssertNotEchoed(ex.ToString());
        }

        [Test]
        public void AddressWithUserInfo_IsRejectedByEveryEntryPoint()
        {
            var address = new Uri("http://addr-user:" + Secret + "@proxy-1382.example:3128");

            var ctor = Assert.Throws<ArgumentException>(() => new UHttpClient(new UHttpClientOptions
            {
                Transport = new MockTransport(),
                DisposeTransport = true,
                Proxy = new ProxySettings { Address = address, AllowPlaintextProxyAuth = true }
            }));
            AssertNotEchoed(ctor.ToString());

            using var request = new UHttpRequest(HttpMethod.GET, new Uri("http://api.example/x"));
            var withProxy = Assert.Throws<ArgumentException>(
                () => request.WithProxy(new ProxySettings { Address = address }));
            AssertNotEchoed(withProxy.ToString());

            var resolve = Assert.Throws<ArgumentException>(() => ProxyEnvironmentResolver.Resolve(
                new Uri("http://api.example/x"), new ProxySettings { Address = address }));
            AssertNotEchoed(resolve.ToString());

            // A ProxySettings stored directly under the public key skips Validate(); the dispatch rejects it.
            using var raw = new UHttpRequest(HttpMethod.GET, new Uri("http://api.example/x"));
            raw.WithMetadata(RequestMetadataKeys.ProxySettings, new ProxySettings { Address = address });
            var dispatch = Assert.Throws<UHttpException>(() => RequestProxyResolver.ResolveForDispatch(raw));
            Assert.AreEqual(UHttpErrorType.InvalidRequest, dispatch.HttpError.Type);
            AssertNotEchoed(dispatch.ToString());
        }

        [Test]
        public void Validate_AddressWithoutUserInfo_AndCredentials_Passes()
        {
            var settings = new ProxySettings
            {
                Address = new Uri("http://proxy-1382.example:3128"),
                Credentials = new NetworkCredential("corp-alice", "p:ss"),
                AllowPlaintextProxyAuth = true
            };

            Assert.DoesNotThrow(() => settings.Validate());
        }

        // ---- #1089 (Core settings share the RFC 7617 rule) ----

        [TestCase("corp:alice", "pass")]
        [TestCase("alice\r\nX-Injected: 1", "pass")]
        [TestCase("alice", "pa\u0000ss")]
        [TestCase("alice", "pa\u007Fss")]
        public void Validate_CredentialsBasicCannotSend_ThrowsWithoutEchoingThem(string user, string password)
        {
            var settings = new ProxySettings
            {
                Address = new Uri("http://proxy-1089.example:3128"),
                Credentials = new NetworkCredential(user, password),
                AllowPlaintextProxyAuth = true
            };

            var ex = Assert.Throws<ArgumentException>(() => settings.Validate());

            Assert.AreEqual("Credentials", ex.ParamName);
            StringAssert.Contains("RFC 7617", ex.Message);
            StringAssert.DoesNotContain("alice", ex.ToString());
        }

        // ---- #551 ----

        [TestCase("socks5://env-user:env-secret-551@proxy-551.example:1080")]
        [TestCase("https://proxy-551.example:8443")]
        public void UnsupportedEnvironmentProxy_BuilderDoesNotThrow_SendFailsTyped(string httpsProxy)
        {
            WithEnvironment("HTTPS_PROXY", httpsProxy, () =>
            {
                using var client = new UHttpClient(new UHttpClientOptions
                {
                    Transport = new RawSocketTransport(),
                    DisposeTransport = true
                });

                UHttpRequest request = null;
                Assert.DoesNotThrow(() => request = client.Get("https://api-551.example/x"));
                using (request)
                {
                    var ex = AssertAsync.ThrowsAsync<UHttpException>(async () => await request.SendBufferedAsync());

                    Assert.AreEqual(UHttpErrorType.InvalidRequest, ex.HttpError.Type, ex.ToString());
                    StringAssert.Contains("HTTPS_PROXY", ex.HttpError.Message);
                    StringAssert.DoesNotContain("env-secret-551", ex.ToString());
                    StringAssert.DoesNotContain("proxy-551.example", ex.ToString());
                }
            });
        }

        [Test]
        public void EnvironmentUserInfoWithoutConsent_BuilderDoesNotThrow_DispatchFailsTyped()
        {
            WithEnvironment("HTTP_PROXY", "http://env-user:env-secret-551@proxy-551.example:3128", () =>
            {
                using var client = new UHttpClient(new UHttpClientOptions
                {
                    Transport = new MockTransport(),
                    DisposeTransport = true
                });

                UHttpRequest request = null;
                Assert.DoesNotThrow(() => request = client.Get("http://api-551.example/x"));
                using (request)
                {
                    var ex = Assert.Throws<UHttpException>(() => RequestProxyResolver.ResolveForDispatch(request));
                    Assert.AreEqual(UHttpErrorType.InvalidRequest, ex.HttpError.Type);
                    StringAssert.Contains("AllowPlaintextProxyAuth", ex.HttpError.Message);
                    StringAssert.DoesNotContain("env-secret-551", ex.ToString());
                    StringAssert.DoesNotContain("proxy-551.example", ex.ToString());
                }
            });
        }

        [Test]
        public void EnvironmentProxy_IsReadOncePerClient()
        {
            WithEnvironment("HTTP_PROXY", "http://proxy-a.example:8080", () =>
            {
                using var client = new UHttpClient(new UHttpClientOptions
                {
                    Transport = new MockTransport(),
                    DisposeTransport = true
                });

                using (var first = client.Get("http://api-551.example/x"))
                    Assert.AreEqual("proxy-a.example", RequestProxyResolver.ResolveForDispatch(first).Address.Host);

                Environment.SetEnvironmentVariable("HTTP_PROXY", "socks5://proxy-b.example:1080");

                using var second = client.Get("http://api-551.example/y");
                Assert.AreEqual("proxy-a.example", RequestProxyResolver.ResolveForDispatch(second).Address.Host);

                // A redirect hop to another host re-resolves against the same snapshot.
                using var hop = new UHttpRequest(HttpMethod.GET, new Uri("http://other-551.example/z"));
                hop.WithMetadata(second.Metadata);
                Assert.AreEqual("proxy-a.example", RequestProxyResolver.ResolveForDispatch(hop).Address.Host);

                // A new client reads the environment again.
                using var otherClient = new UHttpClient(new UHttpClientOptions
                {
                    Transport = new MockTransport(),
                    DisposeTransport = true
                });
                using var third = otherClient.Get("http://api-551.example/x");
                Assert.Throws<UHttpException>(() => RequestProxyResolver.ResolveForDispatch(third));
            });
        }

        private static void AssertNotEchoed(string text)
        {
            StringAssert.DoesNotContain(Secret, text);
            StringAssert.DoesNotContain("addr-user", text);
            StringAssert.DoesNotContain("proxy-1382.example", text);
        }

        private static void WithEnvironment(string name, string value, Action body)
        {
            var saved = new string[EnvNames.Length];
            for (var i = 0; i < EnvNames.Length; i++)
                saved[i] = Environment.GetEnvironmentVariable(EnvNames[i]);

            try
            {
                // Windows environment names are case-insensitive: clear every spelling before setting one.
                foreach (var envName in EnvNames)
                    Environment.SetEnvironmentVariable(envName, null);
                Environment.SetEnvironmentVariable(name, value);

                body();
            }
            finally
            {
                foreach (var envName in EnvNames)
                    Environment.SetEnvironmentVariable(envName, null);
                for (var i = 0; i < EnvNames.Length; i++)
                {
                    if (saved[i] != null)
                        Environment.SetEnvironmentVariable(EnvNames[i], saved[i]);
                }
            }
        }
    }
}
