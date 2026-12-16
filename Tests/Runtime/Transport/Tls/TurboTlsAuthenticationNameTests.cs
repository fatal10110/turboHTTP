using System;
using System.Collections.Generic;
using System.Text;
using NUnit.Framework;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// The BouncyCastle host-name mismatch alert carries no server-controlled subjectAltName text
    /// (#916): dNSName values are IA5String bytes the server chooses (CR/LF, control characters, any
    /// length), and the alert message reaches exceptions, logs and monitors.
    /// </summary>
    /// <remarks>
    /// The leaf is assembled from raw DER here (no platform X509 API, no key or signature: only the
    /// leaf checks run, and host identity is the first of them), so the hostile names are exact bytes.
    /// </remarks>
    [TestFixture]
    public class TurboTlsAuthenticationNameTests
    {
        private const string Host = "example.com";

        // Fixed text of the mismatch message plus the caller's host; any server text pushes past it.
        private const int MaxMessageLength = 200;

        private const string InjectedMarker = "Injected-Header";
        private static readonly DateTime Now = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        [Test]
        public void HostMismatch_HostileDnsNames_MessageCarriesCountsOnly()
        {
            var oversized = new string('a', 5000) + ".example";
            var der = BuildLeaf(
                "evil.example\r\n" + InjectedMarker + ": x",
                oversized,
                "bell\u0007esc\u001b.example");

            var message = TlsHostnameValidationTests.AssertTlsFatalAlert(
                () => TlsHostnameValidationTests.InvokeValidateLeaf(der, Host, Now));

            AssertNoControlCharacters(message);
            Assert.LessOrEqual(message.Length, MaxMessageLength, message);
            StringAssert.DoesNotContain(InjectedMarker, message);
            StringAssert.DoesNotContain("evil.example", message);
            StringAssert.DoesNotContain("aaaaaaaa", message);
            StringAssert.Contains("does not match host '" + Host + "'", message);
            StringAssert.Contains("dNSName entries: 3", message);
            StringAssert.Contains("iPAddress entries: 0", message);
        }

        [Test]
        public void HostMismatch_PlainDnsName_NameNotEchoed()
        {
            var der = BuildLeaf("other.example");

            var message = TlsHostnameValidationTests.AssertTlsFatalAlert(
                () => TlsHostnameValidationTests.InvokeValidateLeaf(der, Host, Now));

            StringAssert.DoesNotContain("other.example", message);
            StringAssert.Contains("dNSName entries: 1", message);
        }

        [Test]
        public void HostMatch_SanAmongHostileNames_Succeeds()
        {
            // The hostile entries do not break matching of a valid entry: only the message changed.
            var der = BuildLeaf("evil.example\r\n" + InjectedMarker + ": x", Host);

            Assert.DoesNotThrow(() => TlsHostnameValidationTests.InvokeValidateLeaf(der, Host, Now));
        }

        private static void AssertNoControlCharacters(string message)
        {
            foreach (var c in message)
            {
                if (c < 0x20 || c == 0x7F)
                    Assert.Fail("Control character U+" + ((int)c).ToString("X4") + " in: " + message);
            }
        }

        // --- Minimal DER (X.690) for an unsigned v3 leaf with a subjectAltName of dNSName entries.

        private static byte[] BuildLeaf(params string[] dnsNames)
        {
            var sha256WithRsa = Seq(Oid(0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x01, 0x0B), Tlv(0x05));
            var rsaEncryption = Seq(Oid(0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x01, 0x01), Tlv(0x05));
            var name = Seq(Tlv(0x31, Seq(Oid(0x55, 0x04, 0x03), Tlv(0x0C, Encoding.ASCII.GetBytes("Test")))));
            var validity = Seq(
                Tlv(0x17, Encoding.ASCII.GetBytes("260101000000Z")),
                Tlv(0x17, Encoding.ASCII.GetBytes("360101000000Z")));
            // RSAPublicKey { modulus 1, exponent 3 }: never parsed by the leaf checks.
            var spki = Seq(rsaEncryption, Tlv(0x03, Concat(new byte[] { 0x00 }, Seq(Int(1), Int(3)))));

            var generalNames = new List<byte[]>();
            foreach (var dnsName in dnsNames)
            {
                // [2] IMPLICIT IA5String: the raw bytes, control characters included.
                var bytes = new byte[dnsName.Length];
                for (int i = 0; i < dnsName.Length; i++)
                    bytes[i] = (byte)dnsName[i];
                generalNames.Add(Tlv(0x82, bytes));
            }

            var san = Seq(Oid(0x55, 0x1D, 0x11), Tlv(0x04, Seq(generalNames.ToArray())));
            var extensions = Tlv(0xA3, Seq(san));

            var tbs = Seq(
                Tlv(0xA0, Int(2)),
                Int(1),
                sha256WithRsa,
                name,
                validity,
                name,
                spki,
                extensions);

            return Seq(tbs, sha256WithRsa, Tlv(0x03, new byte[] { 0x00, 0x00 }));
        }

        private static byte[] Int(byte value) => Tlv(0x02, new[] { value });

        private static byte[] Oid(params byte[] content) => Tlv(0x06, content);

        private static byte[] Seq(params byte[][] parts) => Tlv(0x30, Concat(parts));

        private static byte[] Tlv(byte tag, params byte[][] parts)
        {
            var content = Concat(parts);
            byte[] length;
            if (content.Length < 0x80)
                length = new[] { (byte)content.Length };
            else if (content.Length <= 0xFF)
                length = new byte[] { 0x81, (byte)content.Length };
            else
                length = new byte[] { 0x82, (byte)(content.Length >> 8), (byte)content.Length };

            return Concat(new[] { tag }, length, content);
        }

        private static byte[] Concat(params byte[][] parts)
        {
            int total = 0;
            foreach (var part in parts)
                total += part.Length;

            var result = new byte[total];
            int offset = 0;
            foreach (var part in parts)
            {
                Buffer.BlockCopy(part, 0, result, offset, part.Length);
                offset += part.Length;
            }

            return result;
        }
    }
}
