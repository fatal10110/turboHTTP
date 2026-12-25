using System;
using System.Text;
using NUnit.Framework;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #1872: the shared definition of a form body without a media type. Each case is also read one byte at a time.
    /// </summary>
    [TestFixture]
    public sealed class UntypedFormProbeTests
    {
        private static readonly Func<string, bool> IsSensitive =
            name => RedactionDefaults.NormalizeFieldName(name) is "password" or "accesstoken";

        [TestCase("password=x")]
        [TestCase("user=a&password=x")]
        [TestCase("password=x&user=a")]
        [TestCase("password=")]
        [TestCase("Access-Token=x")]
        [TestCase("p%61ssword=x")]
        [TestCase("access%5Ftoken=x")]
        [TestCase("access%5ftoken=x")]
        [TestCase("access+token=x")]
        [TestCase("access%20token=x")]
        [TestCase("&password=x")]
        [TestCase("flag&password=x")]
        [TestCase("flag&&=&password=x")]
        [TestCase("password=x\r\n", Description = "a trailing line end")]
        [TestCase("password=my secret", Description = "not escaped by whoever wrote it")]
        [TestCase("user=Tom & Jerry&password=x")]
        [TestCase("note=a\nb\tc&password=x")]
        [TestCase("name=\u043F\u0430\u0440&password=\u00FC")]
        [TestCase("token==&password=a=b/c+d==")]
        [TestCase("https://host/callback?state=1&access_token=x")]
        public void Form_IsRecognised(string body)
        {
            AssertForm(true, Encoding.UTF8.GetBytes(body));
        }

        [TestCase("")]
        [TestCase("password")]
        [TestCase("user=a&password")]
        [TestCase("user=password")]
        [TestCase("a=1&b=2")]
        [TestCase("a=b=password=x")]
        [TestCase("p%2561ssword=x", Description = "decoded once")]
        [TestCase("password%3Dx")]
        [TestCase("The password=x is wrong")]
        [TestCase("password = x")]
        [TestCase("line\npassword=x")]
        [TestCase(" password=x")]
        [TestCase("see http://host/?a=1&password=x")]
        [TestCase("<a href=\"/x?a=1&password=x\">")]
        [TestCase("<a>1&password=x</a>")]
        [TestCase("{\"q\":\"a=1&password=x\"}")]
        [TestCase("[\"a=1&password=x\"]")]
        [TestCase("\u0001&password=x")]
        [TestCase("password=x\u007F")]
        [TestCase("QUJDRA==")]
        public void OtherBody_IsNotRecognised(string body)
        {
            AssertForm(false, Encoding.UTF8.GetBytes(body));
        }

        // Not a [TestCase] argument: an IL2CPP player drops a NUL at the end of an attribute string. A literal in a
        // method body keeps it (#1514, #1906).
        [Test]
        public void BodyWithTrailingNul_IsNotRecognised()
        {
            AssertForm(false, Encoding.UTF8.GetBytes("password=x" + (char)0));
        }

        // An attacker cannot make the probe keep more than MaxNameBytes, nor hide a name by padding it.
        [Test]
        public void LongName_IsBounded_AndErrsTowardRedaction()
        {
            const int max = UntypedFormProbe.MaxNameBytes;
            AssertForm(false, Encoding.UTF8.GetBytes(new string('A', max) + "="));
            AssertForm(false, Encoding.UTF8.GetBytes(new string('A', max + 1) + "=="));
            AssertForm(true, Encoding.UTF8.GetBytes(new string('A', max + 1) + "=&password=x"));
            AssertForm(true, Encoding.UTF8.GetBytes("pass" + new string('_', 3 * max) + "word=x"));
            AssertForm(true, Encoding.UTF8.GetBytes(
                "pass" + new StringBuilder().Insert(0, "%5F", max).ToString() + "word=x"));
        }

        [Test]
        public void Predicate_IsRequired()
        {
            Assert.Throws<ArgumentNullException>(() => new UntypedFormProbe(null));
        }

        private static void AssertForm(bool expected, byte[] body)
        {
            Assert.AreEqual(expected, UntypedFormProbe.Matches(body, IsSensitive), "whole");
            foreach (var chunk in new[] { 1, 3, 1000 })
            {
                var probe = new UntypedFormProbe(IsSensitive);
                for (int i = 0; i < body.Length; i += chunk)
                    probe.Read(body.AsSpan(i, Math.Min(chunk, body.Length - i)));
                Assert.AreEqual(expected, probe.IsForm, "chunks of " + chunk);
            }
        }
    }
}
