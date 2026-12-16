using System;
using System.Net;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1089: Basic sends base64(user-id ":" password), so a user-id with ':' or a control character in
    /// either part is rejected (RFC 7617 section 2). The header for valid credentials is unchanged
    /// (ProxyTunnelConnectorTests asserts "Basic dXNlcjpwYXNz" for user/pass).
    /// </summary>
    [TestFixture]
    public class ProxyCredentialsValidationTests
    {
        [TestCase("corp:alice", "secret-1089")]
        [TestCase("alice\r\nX-Injected: 1", "secret-1089")]
        [TestCase("ali\u007Fce", "secret-1089")]
        [TestCase("alice", "secret\n1089")]
        public void Constructor_CredentialsBasicCannotSend_ThrowsWithoutEchoingThem(string user, string password)
        {
            var ex = Assert.Throws<ArgumentException>(() => new ProxyCredentials(user, password));

            StringAssert.Contains("RFC 7617", ex.Message);
            StringAssert.DoesNotContain("alice", ex.ToString());
            StringAssert.DoesNotContain("secret", ex.ToString());
        }

        [Test]
        public void Constructor_ColonInUserId_NamesTheUserNameParameter()
        {
            var ex = Assert.Throws<ArgumentException>(() => new ProxyCredentials("corp:alice", "pass"));
            Assert.AreEqual("username", ex.ParamName);
        }

        [TestCase("user", "pass")]
        [TestCase("alice", "p:ss:word")]
        [TestCase("üser", "pässword")]
        [TestCase(null, null)]
        public void Constructor_SendableCredentials_AreKept(string user, string password)
        {
            var credentials = new ProxyCredentials(user, password);

            Assert.AreEqual(user ?? string.Empty, credentials.Username);
            Assert.AreEqual(password ?? string.Empty, credentials.Password);
        }

        [Test]
        public void FromProxySettings_ColonInUserId_Throws()
        {
            var settings = new ProxySettings
            {
                Address = new Uri("http://127.0.0.1:3128"),
                Credentials = new NetworkCredential("corp:alice", "pass"),
                AllowPlaintextProxyAuth = true
            };

            Assert.Throws<ArgumentException>(() => WebSocketProxySettings.FromProxySettings(settings));
        }
    }
}
