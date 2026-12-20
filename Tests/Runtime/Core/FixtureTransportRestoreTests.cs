using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #883: a fixture that resets <see cref="HttpTransportFactory"/> restores the default registration in
    /// its TearDown, so a later fixture that reads <see cref="HttpTransportFactory.Default"/> without a
    /// SetUp of its own (ConnectionOptionsTests before #883) passes whatever order the runner picks.
    /// The fixtures' SetUp/TearDown run here in the order NUnit runs them; no test method is called.
    /// </summary>
    [TestFixture]
    public class FixtureTransportRestoreTests
    {
        [TearDown]
        public void TearDown()
        {
            HttpTransportFactory.DetachCreatedDefault()?.Dispose();
            HttpTransportFactory.Reset();
            TurboHttpBootstrap.RegisterDefaultTransports();
        }

        [Test]
        public void UHttpClientTests_TearDown_LeavesTheDefaultTransportRegistered()
        {
            var fixture = new UHttpClientTests();
            fixture.SetUp();
            fixture.TearDown();

            AssertDefaultTransportAvailable();
        }

        [Test]
        public void UHttpRequestJsonTests_TearDown_LeavesTheDefaultTransportRegistered()
        {
            var fixture = new UHttpRequestJsonTests();
            fixture.SetUp();
            fixture.TearDown();

            AssertDefaultTransportAvailable();
        }

        [Test]
        public void ConnectionOptionsTests_SetUp_RegistersTheTransportAfterAReset()
        {
            HttpTransportFactory.Reset();

            new ConnectionOptionsTests().SetUp();

            AssertDefaultTransportAvailable();
        }

        private static void AssertDefaultTransportAvailable()
        {
            IHttpTransport transport = null;
            Assert.DoesNotThrow(() => transport = HttpTransportFactory.Default,
                "HttpTransportFactory.Default must resolve after the fixture's cleanup");
            Assert.IsNotNull(transport);
        }
    }
}
