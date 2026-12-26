using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.Shipped
{
    /// <summary>
    /// #1917: a release player for Android (or iOS, with the ios shadow variant) refuses cleartext by default.
    /// Tools~/ci/test_mobile_cleartext.py covers the other build targets from the compile-time condition.
    /// </summary>
    [TestFixture]
    public sealed class ShippedCleartextDefaultTests
    {
        [Test]
        public void ReleaseMobilePlayer_RefusesCleartextByDefault()
        {
            Assert.IsFalse(CleartextTrafficPolicy.DefaultAllowCleartext);
            Assert.IsFalse(new UHttpClientOptions().AllowCleartext);
            Assert.IsFalse(new WebSocketConnectionOptions().AllowCleartext);
        }
    }
}
