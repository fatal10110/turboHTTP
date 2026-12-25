using System;
using System.Collections.Generic;
using System.Globalization;
using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #565, #812: the matches of every rule form, malformed ones included. The table was recorded on the
    /// matcher that parsed the rule text on every call; the parsed-once rules must decide the same.
    /// The whole table runs under two cultures and must give the same results (#1903).
    /// </summary>
    [TestFixture("")]
    [TestFixture("he-IL")]
    public class ProxyBypassRuleTableTests
    {
        private readonly CultureInfo _culture;
        private CultureInfo _previousCulture;

        public ProxyBypassRuleTableTests(string culture)
        {
            _culture = new CultureInfo(culture);
            if (culture.Length > 0)
            {
                // The he-IL signs start with a left-to-right mark in ICU data. Set here, because the data a
                // runtime carries differs: with an ASCII sign the culture would not affect the parse.
                _culture.NumberFormat.PositiveSign = "\u200E+";
                _culture.NumberFormat.NegativeSign = "\u200E-";
            }
        }

        [SetUp]
        public void SetCulture()
        {
            _previousCulture = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = _culture;
        }

        [TearDown]
        public void RestoreCulture()
        {
            CultureInfo.CurrentCulture = _previousCulture;
        }

        // Exact names.
        [TestCase("example.com", "example.com", 443, true)]
        [TestCase("example.com", "EXAMPLE.com", 443, true)]
        [TestCase("example.com", "api.example.com", 443, false)]
        [TestCase(" \texample.com ", "example.com", 443, true)]
        [TestCase("*", "example.com", 443, false)]
        [TestCase("*example.com", "example.com", 443, false)]
        // ":port".
        [TestCase("example.com:443", "example.com", 443, true)]
        [TestCase("example.com:443", "example.com", 80, false)]
        [TestCase("example.com: 443", "example.com", 443, true)]
        [TestCase("example.com:+443", "example.com", 443, true)]
        [TestCase("example.com:", "example.com", 443, false)]
        [TestCase("example.com:https", "example.com", 443, false)]
        [TestCase("example.com:99999999999", "example.com", 443, false)]
        [TestCase(":443", "example.com", 443, false)]
        // Subdomains only, and apex with subdomains.
        [TestCase("*.example.com", "a.b.example.com", 443, true)]
        [TestCase("*.example.com", "example.com", 443, false)]
        [TestCase("*.example.com", "badexample.com", 443, false)]
        [TestCase("*.example.com:8443", "api.example.com", 8443, true)]
        [TestCase("*.example.com:8443", "api.example.com", 443, false)]
        [TestCase("*.", "example.com", 443, false)]
        [TestCase("*.", "example.com.", 443, true)]
        [TestCase(".example.com", "example.com", 443, true)]
        [TestCase(".example.com", "API.Example.com", 443, true)]
        [TestCase(".example.com", "badexample.com", 443, false)]
        [TestCase(".example.com:8443", "example.com", 8443, true)]
        [TestCase(".example.com:8443", "example.com", 443, false)]
        [TestCase(".", "example.com", 443, false)]
        [TestCase(".", "example.com.", 443, true)]
        // IPv4 CIDR.
        [TestCase("10.0.0.0/8", "10.1.2.3", 443, true)]
        [TestCase("10.0.0.0/8", "11.1.2.3", 443, false)]
        [TestCase("10.0.0.0/8", "example.com", 443, false)]
        [TestCase("10.1.2.3/8", "10.200.0.1", 443, true)]
        [TestCase("192.168.4.0/22", "192.168.7.255", 443, true)]
        [TestCase("192.168.4.0/22", "192.168.8.0", 443, false)]
        [TestCase("10.0.0.1/32", "10.0.0.1", 443, true)]
        [TestCase("10.0.0.1/32", "10.0.0.2", 443, false)]
        [TestCase("0.0.0.0/0", "203.0.113.9", 443, true)]
        [TestCase("0.0.0.0/0", "::1", 443, false)]
        [TestCase("10.0.0.0/8:443", "10.1.2.3", 443, true)]
        [TestCase("10.0.0.0/8:443", "10.1.2.3", 80, false)]
        [TestCase("10.0.0.0/+8", "10.1.2.3", 443, true)]
        [TestCase("10.0.0.0/+8", "11.1.2.3", 443, false)]
        [TestCase("10.0.0.0/33", "10.0.0.0", 443, false)]
        [TestCase("10.0.0.0/-1", "10.0.0.0", 443, false)]
        [TestCase("10.0.0.0/x", "10.0.0.0", 443, false)]
        [TestCase("10.0.0.0/", "10.0.0.0", 443, false)]
        [TestCase("/8", "10.0.0.0", 443, false)]
        [TestCase("example.com/8", "example.com", 443, false)]
        [TestCase("10.0.0.0/8/8", "10.0.0.0", 443, false)]
        // IPv6 literals and CIDR; an IPv4-mapped address on either side compares as IPv4.
        [TestCase("::1", "::1", 80, true)]
        [TestCase("::1", "[::1]", 80, true)]
        [TestCase("[::1]", "::1", 80, true)]
        [TestCase("[::1]:80", "::1", 80, true)]
        [TestCase("[::1]:80", "::1", 443, false)]
        [TestCase("[::1]:+80", "::1", 80, true)]
        [TestCase("[::1]:x", "::1", 80, false)]
        [TestCase("[::1", "::1", 80, false)]
        [TestCase("[]", "::1", 80, false)]
        [TestCase("[]:80", "::1", 80, false)]
        [TestCase("0:0:0:0:0:0:0:1", "::1", 80, false)]
        [TestCase("fd00::/8", "fdff::1", 80, true)]
        [TestCase("fd00::/8", "fe00::1", 80, false)]
        [TestCase("fd00::/8", "10.0.0.1", 80, false)]
        [TestCase("[fd00::/8]:80", "fd12::1", 80, true)]
        [TestCase("[fd00::/8]:80", "fd12::1", 443, false)]
        [TestCase("2001:db8::/33", "2001:db8:7fff::1", 80, true)]
        [TestCase("2001:db8::/33", "2001:db8:8000::1", 80, false)]
        [TestCase("::1/129", "::1", 80, false)]
        [TestCase("10.0.0.0/8", "::ffff:10.1.2.3", 80, true)]
        [TestCase("10.0.0.0/8", "::ffff:11.1.2.3", 80, false)]
        [TestCase("::ffff:10.0.0.0/8", "10.1.2.3", 80, true)]
        [TestCase("::ffff:10.0.0.0/104", "10.1.2.3", 80, false)]
        [TestCase("::ffff:10.0.0.0/104", "::ffff:10.1.2.3", 80, true)]
        [TestCase("::ffff:10.0.0.0/104", "::ffff:11.1.2.3", 80, false)]
        public void Rule_Decides(string rule, string host, int port, bool expected)
        {
            var rules = new[] { null, " ", "unrelated.test", rule };
            Assert.AreEqual(expected, ProxyBypassMatcher.IsBypassed(host, port, rules), "matcher");

            // The same rule on the settings, asked twice: the second answer comes from the parsed rules.
            var settings = new ProxySettings { Address = new Uri("http://proxy.example:8080"), BypassList = rules };
            var target = new UriBuilder("http", host.Trim('[', ']'), port).Uri;
            var first = ProxyEnvironmentResolver.Resolve(target, settings);
            Assert.AreEqual(expected, first == null, "settings");
            Assert.AreSame(first, ProxyEnvironmentResolver.Resolve(target, settings), "settings, asked again");
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase(" ")]
        public void BlankHost_IsNeverBypassed(string host)
        {
            Assert.IsFalse(ProxyBypassMatcher.IsBypassed(host, 443, new[] { "*.", ".", "example.com" }));
        }

        [Test]
        public void NullOrEmptyRules_BypassNothing()
        {
            Assert.IsFalse(ProxyBypassMatcher.IsBypassed("example.com", 443, null));
            Assert.IsFalse(ProxyBypassMatcher.IsBypassed("example.com", 443, new string[0]));
            Assert.IsFalse(ProxyBypassMatcher.IsBypassed("example.com", 443, new[] { null, "", "  " }));
        }

        [Test]
        public void CallerOwnedBypassList_ChangesAreSeen()
        {
            var target = new Uri("http://api.example.com/");
            var rules = new List<string> { "other.test" };
            var settings = new ProxySettings { Address = new Uri("http://proxy.example:8080"), BypassList = rules };
            Assert.AreSame(settings, ProxyEnvironmentResolver.Resolve(target, settings));

            rules[0] = "*.example.com";
            Assert.IsNull(ProxyEnvironmentResolver.Resolve(target, settings), "entry replaced in place");

            rules.Clear();
            Assert.AreSame(settings, ProxyEnvironmentResolver.Resolve(target, settings), "cleared");

            rules.Add("other.test");
            rules.Add(".example.com");
            Assert.IsNull(ProxyEnvironmentResolver.Resolve(target, settings), "entries added");

            settings.BypassList = new[] { "other.test" };
            Assert.AreSame(settings, ProxyEnvironmentResolver.Resolve(target, settings), "list replaced");

            settings.BypassList = null;
            Assert.AreSame(settings, ProxyEnvironmentResolver.Resolve(target, settings), "null list");
        }

        [Test]
        public void Clone_KeepsItsRules_WhenTheOriginalListChanges()
        {
            var target = new Uri("http://api.example.com/");
            var rules = new List<string> { "*.example.com" };
            var original = new ProxySettings { Address = new Uri("http://proxy.example:8080"), BypassList = rules };
            var clone = original.Clone();

            rules[0] = "other.test";

            Assert.IsNull(ProxyEnvironmentResolver.Resolve(target, clone));
            Assert.AreSame(original, ProxyEnvironmentResolver.Resolve(target, original));
        }
    }
}
