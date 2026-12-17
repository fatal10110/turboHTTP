using System;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #548: one bypass grammar for HTTP and WebSocket. <see cref="WebSocketProxySettings.ShouldBypass(string, int)"/>
    /// decides every rule of <see cref="ProxySettings.BypassList"/> exactly as <see cref="ProxyBypassMatcher"/>
    /// does for HTTP requests, both for its own settings and for settings built from Core's.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketProxyBypassParityTests
    {
        private static readonly Uri ProxyUri = new Uri("http://proxy.example:3128");

        // The issue's list: .domain, IPv4 CIDR and a host with a port.
        private static readonly string[] IssueRules = { ".corp.example", "10.0.0.0/8", "localhost:8080" };

        // The rest of the grammar: exact name, *.domain, IPv6 CIDR, bare and bracketed IPv6 with a port,
        // and an internationalized name.
        private static readonly string[] GrammarRules =
        {
            "exact.example", "*.wild.example", "fd00::/8", "::1", "[::2]:8443", "münchen.de"
        };

        [TestCase("corp.example", 443, true)]
        [TestCase("api.corp.example", 443, true)]
        [TestCase("deep.api.corp.example", 80, true)]
        [TestCase("API.CORP.EXAMPLE", 443, true)]
        [TestCase("corp.example.org", 443, false)]
        [TestCase("notcorp.example", 443, false)]
        [TestCase("10.0.0.1", 80, true)]
        [TestCase("10.255.255.255", 443, true)]
        [TestCase("11.0.0.1", 80, false)]
        [TestCase("localhost", 8080, true)]
        [TestCase("localhost", 80, false)]
        [TestCase("localhost", 443, false)]
        public void IssueBypassList_WebSocketMatchesHttp(string host, int port, bool expected)
        {
            AssertParity(IssueRules, host, port, expected);
        }

        [TestCase("exact.example", 443, true)]
        [TestCase("sub.exact.example", 443, false)]
        [TestCase("a.wild.example", 443, true)]
        [TestCase("wild.example", 443, false)]
        [TestCase("fd12::1", 443, true)]
        [TestCase("fe80::1", 443, false)]
        [TestCase("::1", 80, true)]
        [TestCase("[::1]", 443, true)]
        [TestCase("::2", 8443, true)]
        [TestCase("[::2]", 8443, true)]
        [TestCase("::2", 443, false)]
        [TestCase("xn--mnchen-3ya.de", 443, true)]
        [TestCase("münchen.de", 443, true)]
        public void FullGrammar_WebSocketMatchesHttp(string host, int port, bool expected)
        {
            AssertParity(GrammarRules, host, port, expected);
        }

        private static void AssertParity(string[] rules, string host, int port, bool expected)
        {
            var webSocket = new WebSocketProxySettings(ProxyUri, null, rules);
            var fromCore = WebSocketProxySettings.FromProxySettings(
                new ProxySettings { Address = ProxyUri, BypassList = rules });

            Assert.AreEqual(expected, ProxyBypassMatcher.IsBypassed(host, port, rules), "HTTP matcher");
            Assert.AreEqual(expected, webSocket.ShouldBypass(host, port), "WebSocket settings");
            Assert.AreEqual(expected, fromCore.ShouldBypass(host, port), "WebSocket settings from ProxySettings");
        }
    }
}
