using System;
using System.Net;
using System.Security;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;
using TurboHTTP.Transport;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #1382: an explicit proxy address with user information is rejected without echoing it.
    /// #1089: proxy credentials that Basic cannot send (RFC 7617 section 2) are rejected.
    /// #1659: a ProxySettings set directly in the request metadata gets the same check at the send.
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

        // ---- #1513: NUL cases of the #1089 rule, in method bodies rather than [TestCase] arguments
        // (IL2CPP drops a trailing NUL from an attribute string; a method-body literal keeps it, #1514) ----

        private const char Nul = (char)0;

        [Test]
        public void CanSend_NulInEitherPart_IsRefused()
        {
            Assert.IsFalse(ProxyBasicCredentials.CanSend("alice", "pa" + Nul + "ss"), "NUL in the password");
            Assert.IsFalse(ProxyBasicCredentials.CanSend("al" + Nul + "ice", "pass"), "NUL in the user name");
            Assert.IsFalse(ProxyBasicCredentials.CanSend("alice", "pass" + Nul), "trailing NUL");
            Assert.IsTrue(ProxyBasicCredentials.CanSend("alice", "pass"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Validate_NulInCredentials_ThrowsWithoutEchoingThem(bool inUserName)
        {
            var user = inUserName ? "al" + Nul + "ice" : "alice";
            var password = inUserName ? "pass" : "nul-secret" + Nul + "-1513";

            // Unity's NetworkCredential.Password returns this password cut at the NUL ("nul-secret"), so the
            // check cannot rely on that value alone. CoreCLR returns it whole. Both must be rejected.
            var settings = NulSettings(new NetworkCredential(user, password));

            AssertRejectedWithoutEcho(() => settings.Validate());
        }

        [Test]
        public void PasswordCutAtNul_IsRejectedByEveryEntryPoint()
        {
            // A credential built from a SecureString returns the cut password on CoreCLR as well, so this
            // covers Unity's behavior on every runtime.
            using var secure = new SecureString();
            foreach (var c in "nul-secret" + Nul + "-1513")
                secure.AppendChar(c);
            var settings = NulSettings(new NetworkCredential("alice", secure));

            AssertRejectedWithoutEcho(() => settings.Validate());

            // The client validates its own copy of the options, so the copy must not lose the difference.
            AssertRejectedWithoutEcho(() => settings.Clone().Validate());
            AssertRejectedWithoutEcho(() => new UHttpClient(new UHttpClientOptions
            {
                Transport = new MockTransport(),
                DisposeTransport = true,
                Proxy = settings
            }));

            using var request = new UHttpRequest(HttpMethod.GET, new Uri("http://api-1513.example/x"));
            AssertRejectedWithoutEcho(() => request.WithProxy(settings));
        }

        // ---- #1659: a ProxySettings set directly in the metadata skips Validate() ----

        [TestCase("al:ice", "raw-secret-1659")]
        [TestCase("alice\r\nX-Injected: 1", "raw-secret-1659")]
        [TestCase("alice", "raw-secret\u007F-1659")]
        public void RawMetadataSettings_CredentialsBasicCannotSend_FailTheSendWithoutEcho(string user, string password)
        {
            AssertRawSendRejectedWithoutEcho(new NetworkCredential(user, password));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RawMetadataSettings_NulInCredentials_FailTheSendWithoutEcho(bool inUserName)
        {
            AssertRawSendRejectedWithoutEcho(inUserName
                ? new NetworkCredential("al" + Nul + "ice", "raw-secret-1659")
                : new NetworkCredential("alice", "raw-secret" + Nul + "-1659"));
        }

        [Test]
        public void RawMetadataSettings_PasswordCutAtNul_FailTheSendWithoutEcho()
        {
            // As in PasswordCutAtNul_IsRejectedByEveryEntryPoint: Password returns "raw-secret" on every runtime.
            using var secure = new SecureString();
            foreach (var c in "raw-secret" + Nul + "-1659")
                secure.AppendChar(c);

            AssertRawSendRejectedWithoutEcho(new NetworkCredential("alice", secure));
        }

        [Test]
        public void RawMetadataSettings_UnsendableCredentials_AreRejectedLikeValidate_BypassedOrWithoutConsent()
        {
            var bypassed = NulSettings(new NetworkCredential("al:ice", "raw-secret-1659"));
            bypassed.BypassList = new[] { "api-1659.example" };
            AssertDispatchRejectedWithoutEcho(bypassed);

            var withoutConsent = NulSettings(new NetworkCredential("al:ice", "raw-secret-1659"));
            withoutConsent.AllowPlaintextProxyAuth = false;
            AssertDispatchRejectedWithoutEcho(withoutConsent);
        }

        [Test]
        public void RawMetadataSettings_SendableOrNoCredentials_AreHonoured()
        {
            var withCredentials = NulSettings(new NetworkCredential("alice", "p:\u00E4ss"));
            Assert.AreSame(withCredentials, ResolveMetadataValue(withCredentials));

            var withoutCredentials = NulSettings(null);
            Assert.AreSame(withoutCredentials, ResolveMetadataValue(withoutCredentials));
        }

        [Test]
        public void WithProxyOverride_CredentialsAreNotCheckedAgainAtDispatch()
        {
            // WithProxy never stores unsendable credentials. Building the override by hand shows that the
            // dispatch does no credential check for it: WithProxy has already validated the copy.
            var settings = NulSettings(new NetworkCredential("al:ice", "raw-secret-1659"));

            Assert.AreSame(settings, ResolveMetadataValue(new RequestProxyOverride(settings)));
        }

        private static ProxySettings ResolveMetadataValue(object value)
        {
            using var request = new UHttpRequest(HttpMethod.GET, new Uri("http://api-1659.example/x"));
            request.WithMetadata(RequestMetadataKeys.ProxySettings, value);
            return RequestProxyResolver.ResolveForDispatch(request);
        }

        private static void AssertDispatchRejectedWithoutEcho(ProxySettings settings)
        {
            AssertInvalidRequestWithoutEcho(Assert.Throws<UHttpException>(() => ResolveMetadataValue(settings)));
        }

        private static void AssertRawSendRejectedWithoutEcho(NetworkCredential credential)
        {
            using var client = new UHttpClient(new UHttpClientOptions
            {
                Transport = new RawSocketTransport(),
                DisposeTransport = true
            });

            // Loopback, so that a missing check cannot reach a public network.
            var settings = NulSettings(credential);
            settings.Address = new Uri("http://127.0.0.1:9");
            using var request = client.Get("http://api-1659.example/x");
            request.WithMetadata(RequestMetadataKeys.ProxySettings, settings);

            AssertInvalidRequestWithoutEcho(
                AssertAsync.ThrowsAsync<UHttpException>(async () => await request.SendBufferedAsync()));
        }

        private static void AssertInvalidRequestWithoutEcho(UHttpException ex)
        {
            Assert.AreEqual(UHttpErrorType.InvalidRequest, ex.HttpError.Type, ex.HttpError.Message);
            StringAssert.Contains("RFC 7617", ex.HttpError.Message);
            StringAssert.DoesNotContain("alice", ex.ToString());
            StringAssert.DoesNotContain("al:ice", ex.ToString());
            StringAssert.DoesNotContain("al" + Nul + "ice", ex.ToString());
            StringAssert.DoesNotContain("raw-secret", ex.ToString());
        }

        [TestCase("p\u00E4ss:w\u00F6rd \u20AC")]
        [TestCase("")]
        [TestCase(null)]
        public void Clone_KeepsSendableCredentials(string password)
        {
            var clone = NulSettings(new NetworkCredential("alice", password, "corp")).Clone();

            Assert.DoesNotThrow(() => clone.Validate());
            Assert.AreEqual("alice", clone.Credentials.UserName);
            Assert.AreEqual(password ?? string.Empty, clone.Credentials.Password);
            Assert.AreEqual("corp", clone.Credentials.Domain);
        }

        private static ProxySettings NulSettings(NetworkCredential credential)
        {
            return new ProxySettings
            {
                Address = new Uri("http://proxy-1513.example:3128"),
                Credentials = credential,
                AllowPlaintextProxyAuth = true
            };
        }

        private static void AssertRejectedWithoutEcho(TestDelegate action)
        {
            var ex = Assert.Throws<ArgumentException>(action);

            Assert.AreEqual("Credentials", ex.ParamName);
            StringAssert.Contains("RFC 7617", ex.Message);
            StringAssert.DoesNotContain("alice", ex.ToString());
            StringAssert.DoesNotContain("al" + Nul + "ice", ex.ToString());
            StringAssert.DoesNotContain("nul-secret", ex.ToString());
        }

        [Test]
        public void EnvironmentProxy_PercentEncodedNulInUserInfo_IsRejectedBeforeNetworkCredential()
        {
            // The variable's userinfo is percent-decoded and checked as raw strings before TurboHTTP builds a
            // NetworkCredential from it, so a %00 never reaches the proxy hop.
            WithEnvironment("HTTP_PROXY", "http://env-user:env-secret%00-1513@proxy-1513.example:3128", () =>
            {
                var ex = Assert.Throws<UHttpException>(() => ProxyEnvironmentResolver.Resolve(
                    new Uri("http://api-1513.example/x"),
                    new ProxySettings { AllowPlaintextProxyAuth = true }));

                Assert.AreEqual(UHttpErrorType.InvalidRequest, ex.HttpError.Type);
                StringAssert.Contains("HTTP_PROXY", ex.Message);
                StringAssert.Contains("RFC 7617", ex.Message);
                StringAssert.DoesNotContain("env-secret", ex.ToString());
                StringAssert.DoesNotContain("env-user", ex.ToString());
            });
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
