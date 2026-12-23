using System;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #1709: Mono decodes an "xn--" label inside <see cref="Uri.IdnHost"/> and throws
    /// IndexOutOfRangeException when its punycode is malformed; .NET returns the name unchanged.
    /// The Uri tests cover the running runtime (they fail without the fix only on Mono); the
    /// TryGetIdnHost tests throw Mono's exception on every runtime.
    /// </summary>
    [TestFixture]
    public class WireHostMalformedPunycodeTests
    {
        private static readonly string[] MalformedHosts =
        {
            "xn--1.com",
            "xn--zz.example",
            "xn--99999999.com",
        };

        [Test]
        public void TryGetIdnHost_RuntimeIndexesOutOfRange_ReturnsFalse()
        {
            var uri = new Uri("https://xn--1.com/");

            Assert.IsFalse(WireHost.TryGetIdnHost(uri, _ => throw new IndexOutOfRangeException(), out var idnHost));
            Assert.IsNull(idnHost);
        }

        [Test]
        public void TryGetIdnHost_RuntimeRejectsTheName_ReturnsFalse()
        {
            var uri = new Uri("https://xn--1.com/");

            Assert.IsFalse(WireHost.TryGetIdnHost(uri, _ => throw new UriFormatException(), out var idnHost));
            Assert.IsNull(idnHost);
        }

        [Test]
        public void TryGetIdnHost_OtherException_IsNotHidden()
        {
            var uri = new Uri("https://xn--1.com/");

            Assert.Throws<InvalidOperationException>(
                () => WireHost.TryGetIdnHost(uri, _ => throw new InvalidOperationException(), out _));
        }

        [Test]
        public void TryFromUri_MalformedPunycode_ReturnsTheHostOrTheNoALabelError(
            [ValueSource(nameof(MalformedHosts))] string host)
        {
            if (WireHost.TryFromUri(new Uri("https://" + host + "/"), out var wireHost, out var error))
            {
                Assert.AreEqual(host, wireHost);
                Assert.IsNull(error);
                return;
            }

            Assert.IsNull(wireHost);
            Assert.AreEqual(WireHost.NoALabelMessage, error);
        }

        [Test]
        public void LookupHost_MalformedPunycode_ReturnsTheHost([ValueSource(nameof(MalformedHosts))] string host)
        {
            Assert.AreEqual(host, WireHost.LookupHost(new Uri("https://" + host + "/")));
        }

        // The transport turns HttpFieldValidationException into UHttpException(InvalidRequest).
        [Test]
        public void HttpAuthority_MalformedPunycode_ReturnsTheHostOrTheNoALabelError(
            [ValueSource(nameof(MalformedHosts))] string host)
        {
            string authority;
            try
            {
                authority = HttpAuthority.FromUri(new Uri("https://" + host + "/"));
            }
            catch (HttpFieldValidationException ex)
            {
                Assert.AreEqual(WireHost.NoALabelMessage, ex.Message);
                return;
            }

            Assert.AreEqual(host, authority);
        }

        [Test]
        public void HttpAuthority_ValidALabel_IsUnchanged()
        {
            Assert.AreEqual("xn--bcher-kva.example", HttpAuthority.FromUri(new Uri("https://xn--bcher-kva.example/")));
        }
    }
}
