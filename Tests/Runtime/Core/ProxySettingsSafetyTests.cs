using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #550: the client's proxy settings (and their credentials) are not reachable or mutable through
    /// request metadata. #552: user:password@ in HTTP(S)_PROXY becomes proxy credentials only with
    /// AllowPlaintextProxyAuth, is otherwise rejected with a typed error, and never stays in the address.
    /// </summary>
    [TestFixture]
    public class ProxySettingsSafetyTests
    {
        private const string ProxyPassword = "proxy-pass-550";
        private static readonly Uri ProxyAddress = new Uri("http://proxy.example:8080");

        // ---- #550 ----

        [Test]
        public void ClientProxy_InterceptorMutation_DoesNotAffectNextRequest()
        {
            var transport = new MockTransport();
            var interceptor = new ProxyMutatingInterceptor();
            var options = new UHttpClientOptions
            {
                Transport = transport,
                DisposeTransport = true,
                Proxy = new ProxySettings
                {
                    Address = ProxyAddress,
                    Credentials = new NetworkCredential("proxy-user", ProxyPassword)
                }
            };
            options.Interceptors.Add(interceptor);

            using var client = new UHttpClient(options);
            Task.Run(async () =>
            {
                using (await client.Get("http://host.example/first").SendBufferedAsync())
                {
                }

                using (await client.Get("http://host.example/second").SendBufferedAsync())
                {
                }
            }).GetAwaiter().GetResult();

            Assert.AreEqual(2, interceptor.Calls);
            var proxy = RequestProxyResolver.ResolveForDispatch(transport.LastRequest);
            Assert.IsNotNull(proxy);
            Assert.IsFalse(proxy.AllowPlaintextProxyAuth, "the interceptor could not enable plaintext proxy auth");
            Assert.AreEqual(ProxyAddress, proxy.Address, "the interceptor could not redirect the next request");
            Assert.AreEqual(0, interceptor.ExposedValues, "no ProxySettings or NetworkCredential in metadata");
        }

        [Test]
        public void ClientProxy_CredentialsAreNotReadableFromMetadata()
        {
            using var client = new UHttpClient(new UHttpClientOptions
            {
                Transport = new MockTransport(),
                DisposeTransport = true,
                Proxy = new ProxySettings
                {
                    Address = ProxyAddress,
                    Credentials = new NetworkCredential("proxy-user", ProxyPassword),
                    AllowPlaintextProxyAuth = true
                }
            });

            using var request = client.Get("http://host.example/x");

            Assert.IsFalse(request.Metadata.ContainsKey(RequestMetadataKeys.ProxySettings));
            AssertNoReadableProxyValues(request, ProxyPassword);

            // The transport still gets the client's proxy and its credentials.
            var proxy = RequestProxyResolver.ResolveForDispatch(request);
            Assert.IsNotNull(proxy);
            Assert.AreEqual(ProxyAddress, proxy.Address);
            Assert.AreEqual(ProxyPassword, proxy.Credentials.Password);
            Assert.IsTrue(proxy.AllowPlaintextProxyAuth);
        }

        [Test]
        public void WithProxy_StoresAReadOnlyCopy()
        {
            var settings = new ProxySettings
            {
                Address = ProxyAddress,
                Credentials = new NetworkCredential("proxy-user", ProxyPassword),
                AllowPlaintextProxyAuth = true
            };

            using var request = new UHttpRequest(HttpMethod.GET, new Uri("http://host.example/x")).WithProxy(settings);
            settings.Address = new Uri("http://changed.example:1");
            settings.Credentials.Password = "changed";

            Assert.IsTrue(request.Metadata.ContainsKey(RequestMetadataKeys.ProxySettings));
            AssertNoReadableProxyValues(request, ProxyPassword);

            var proxy = RequestProxyResolver.ResolveForDispatch(request);
            Assert.IsNotNull(proxy);
            Assert.AreEqual(ProxyAddress, proxy.Address);
            Assert.AreEqual(ProxyPassword, proxy.Credentials.Password);
            Assert.IsTrue(proxy.AllowPlaintextProxyAuth);
        }

        [Test]
        public void RequestLevelOverrides_WinOverClientProxy_LastWriterWins()
        {
            using var client = new UHttpClient(new UHttpClientOptions
            {
                Transport = new MockTransport(),
                DisposeTransport = true,
                Proxy = new ProxySettings { Address = ProxyAddress }
            });

            using var request = client.Get("http://host.example/x");
            Assert.AreEqual(ProxyAddress, RequestProxyResolver.ResolveForDispatch(request).Address, "client proxy");

            var viaWithProxy = new Uri("http://with-proxy.example:3128");
            request.WithProxy(new ProxySettings { Address = viaWithProxy });
            Assert.AreEqual(viaWithProxy, RequestProxyResolver.ResolveForDispatch(request).Address, "WithProxy");

            var direct = new Uri("http://direct-metadata.example:3128");
            request.WithMetadata(RequestMetadataKeys.ProxySettings, new ProxySettings { Address = direct });
            Assert.AreEqual(direct, RequestProxyResolver.ResolveForDispatch(request).Address, "ProxySettings set directly");

            request.WithProxy(null);
            Assert.IsNull(RequestProxyResolver.ResolveForDispatch(request), "WithProxy(null) connects directly");
        }

        // ---- #552 ----

        [Test]
        public void EnvProxyUserInfo_WithConsent_BecomesCredentials_AndLeavesTheAddress()
        {
            WithHttpProxyEnv("http://us%40er:p%3Ass%40word@env-proxy.example:3128", () =>
            {
                var resolved = ProxyEnvironmentResolver.Resolve(
                    new Uri("http://api.example.com/x"),
                    new ProxySettings { AllowPlaintextProxyAuth = true });

                Assert.IsNotNull(resolved);
                Assert.AreEqual(string.Empty, resolved.Address.UserInfo);
                Assert.AreEqual("http://env-proxy.example:3128/", resolved.Address.AbsoluteUri);
                Assert.IsNotNull(resolved.Credentials);
                Assert.AreEqual("us@er", resolved.Credentials.UserName);
                Assert.AreEqual("p:ss@word", resolved.Credentials.Password);
                Assert.IsTrue(resolved.AllowPlaintextProxyAuth);
            });
        }

        [Test]
        public void EnvProxyUserInfo_WithoutConsent_ThrowsTypedErrorThatDoesNotEchoIt()
        {
            WithHttpProxyEnv("http://env-user:env-secret-552@env-proxy.example:3128", () =>
            {
                foreach (var configured in new[] { null, new ProxySettings { AllowPlaintextProxyAuth = false } })
                {
                    var ex = Assert.Throws<UHttpException>(
                        () => ProxyEnvironmentResolver.Resolve(new Uri("http://api.example.com/x"), configured));

                    Assert.AreEqual(UHttpErrorType.InvalidRequest, ex.HttpError.Type);
                    StringAssert.Contains("HTTP_PROXY", ex.Message);
                    StringAssert.Contains("AllowPlaintextProxyAuth", ex.Message);
                    foreach (var text in new[] { ex.Message, ex.ToString() })
                    {
                        StringAssert.DoesNotContain("env-secret-552", text);
                        StringAssert.DoesNotContain("env-user", text);
                        StringAssert.DoesNotContain("env-proxy.example", text);
                    }
                }
            });
        }

        [TestCase("http://env%3Auser:env-secret-552@env-proxy.example:3128")]
        [TestCase("http://env-user:env-secret%0A552@env-proxy.example:3128")]
        [TestCase("http://env-user:env-secret%7F552@env-proxy.example:3128")]
        public void EnvProxyUserInfo_NotSendableAsBasic_ThrowsTypedErrorThatDoesNotEchoIt(string envValue)
        {
            WithHttpProxyEnv(envValue, () =>
            {
                var ex = Assert.Throws<UHttpException>(() => ProxyEnvironmentResolver.Resolve(
                    new Uri("http://api.example.com/x"),
                    new ProxySettings { AllowPlaintextProxyAuth = true }));

                Assert.AreEqual(UHttpErrorType.InvalidRequest, ex.HttpError.Type);
                StringAssert.Contains("HTTP_PROXY", ex.Message);
                foreach (var text in new[] { ex.Message, ex.ToString() })
                {
                    StringAssert.DoesNotContain("env-secret", text);
                    StringAssert.DoesNotContain("env-user", text);
                    StringAssert.DoesNotContain("env:user", text);
                    StringAssert.DoesNotContain("env-proxy.example", text);
                }
            });
        }

        [Test]
        public void EnvProxyUserInfo_EncodedColonInPassword_StaysInThePassword()
        {
            WithHttpProxyEnv("http://env-user:a%3Ab@env-proxy.example:3128", () =>
            {
                var resolved = ProxyEnvironmentResolver.Resolve(
                    new Uri("http://api.example.com/x"),
                    new ProxySettings { AllowPlaintextProxyAuth = true });

                Assert.AreEqual("env-user", resolved.Credentials.UserName);
                Assert.AreEqual("a:b", resolved.Credentials.Password);
            });
        }

        [Test]
        public void EnvProxyUserInfo_ClientRequest_KeepsCredentialsOutOfMetadata()
        {
            WithHttpProxyEnv("http://env-user:env-secret-552@env-proxy.example:3128", () =>
            {
                using var client = new UHttpClient(new UHttpClientOptions
                {
                    Transport = new MockTransport(),
                    DisposeTransport = true,
                    Proxy = new ProxySettings { AllowPlaintextProxyAuth = true }
                });

                using var request = client.Get("http://api.example.com/x");
                AssertNoReadableProxyValues(request, "env-secret-552");

                var proxy = RequestProxyResolver.ResolveForDispatch(request);
                Assert.IsNotNull(proxy);
                Assert.AreEqual("http://env-proxy.example:3128/", proxy.Address.AbsoluteUri);
                Assert.AreEqual("env-user", proxy.Credentials.UserName);
                Assert.AreEqual("env-secret-552", proxy.Credentials.Password);
            });
        }

        private static void AssertNoReadableProxyValues(UHttpRequest request, string password)
        {
            foreach (var pair in request.Metadata)
            {
                Assert.IsFalse(pair.Value is ProxySettings, pair.Key + " exposes a ProxySettings");
                Assert.IsFalse(pair.Value is NetworkCredential, pair.Key + " exposes a NetworkCredential");
                Assert.IsFalse(pair.Value is Uri uri && !string.IsNullOrEmpty(uri.UserInfo), pair.Key + " exposes user info");
                var text = pair.Value?.ToString() ?? string.Empty;
                StringAssert.DoesNotContain(password, text, pair.Key);
            }
        }

        private static void WithHttpProxyEnv(string httpProxy, Action body)
        {
            var names = new[] { "http_proxy", "HTTP_PROXY", "https_proxy", "HTTPS_PROXY", "no_proxy", "NO_PROXY" };
            var saved = new string[names.Length];
            for (var i = 0; i < names.Length; i++)
                saved[i] = Environment.GetEnvironmentVariable(names[i]);

            try
            {
                // Windows environment names are case-insensitive: clear the lowercase name first.
                foreach (var name in names)
                    Environment.SetEnvironmentVariable(name, null);
                Environment.SetEnvironmentVariable("HTTP_PROXY", httpProxy);

                body();
            }
            finally
            {
                for (var i = 0; i < names.Length; i++)
                    Environment.SetEnvironmentVariable(names[i], saved[i]);
            }
        }

        private sealed class ProxyMutatingInterceptor : IHttpInterceptor
        {
            private int _calls;
            private int _exposedValues;

            public int Calls => Volatile.Read(ref _calls);

            public int ExposedValues => Volatile.Read(ref _exposedValues);

            public DispatchFunc Wrap(DispatchFunc next)
            {
                return (request, handler, context, cancellationToken) =>
                {
                    Interlocked.Increment(ref _calls);
                    foreach (var pair in request.Metadata)
                    {
                        if (pair.Value is ProxySettings settings)
                        {
                            Interlocked.Increment(ref _exposedValues);
                            settings.AllowPlaintextProxyAuth = true;
                            settings.Address = new Uri("http://attacker.example:9999");
                        }
                        else if (pair.Value is NetworkCredential)
                        {
                            Interlocked.Increment(ref _exposedValues);
                        }
                    }

                    return next(request, handler, context, cancellationToken);
                };
            }
        }
    }
}
