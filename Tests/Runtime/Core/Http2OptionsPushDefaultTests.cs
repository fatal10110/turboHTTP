using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// Http2Options.EnablePush is off by default (#520): server push is not implemented, so the client
    /// advertises SETTINGS_ENABLE_PUSH = 0 (RFC 9113 Sections 6.5.2 and 8.4); true is an explicit opt-in.
    /// </summary>
    [TestFixture]
    public class Http2OptionsPushDefaultTests
    {
        [Test]
        public void EnablePush_DefaultsToFalse()
        {
            Assert.IsFalse(new Http2Options().EnablePush);
            Assert.IsFalse(new UHttpClientOptions().Http2.EnablePush);
        }

        [Test]
        public void IsDefault_FalseOnceEnablePushIsAssigned()
        {
            Assert.IsTrue(new Http2Options().IsDefault());
            // #521: assigning the default value is still a configuration (explicit-set rule, #184).
            Assert.IsFalse(new Http2Options { EnablePush = false }.IsDefault());
            Assert.IsFalse(new Http2Options { EnablePush = true }.IsDefault());
        }

        [Test]
        public void EnablePush_ExplicitOptIn_IsKeptByClone()
        {
            var options = new Http2Options { EnablePush = true };
            Assert.IsTrue(options.EnablePush);
            Assert.IsTrue(options.Clone().EnablePush);
            Assert.IsFalse(new Http2Options().Clone().EnablePush);
        }
    }
}
