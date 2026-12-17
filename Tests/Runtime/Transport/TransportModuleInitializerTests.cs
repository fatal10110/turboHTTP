using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// The Transport module initializer registers the raw-socket default only when nothing is
    /// registered, so a late initializer never overwrites an application's registration (#859).
    /// </summary>
    [TestFixture]
    public class TransportModuleInitializerTests
    {
        [SetUp]
        public void SetUp()
        {
            HttpTransportFactory.DetachCreatedDefault()?.Dispose();
            HttpTransportFactory.Reset();
        }

        [TearDown]
        public void TearDown()
        {
            // Leave the registration play-mode entry produced; later fixtures depend on it.
            HttpTransportFactory.DetachCreatedDefault()?.Dispose();
            HttpTransportFactory.Reset();
            TurboHttpBootstrap.RegisterDefaultTransports();
        }

        [Test]
        public void Initializer_WithNothingRegistered_RegistersRawSocketTransport()
        {
            TransportModuleInitializer.Initialize();

            Assert.That(HttpTransportFactory.Default, Is.InstanceOf<RawSocketTransport>());
            Assert.That(HttpTransportFactory.Capabilities,
                Is.EqualTo(RawSocketTransport.Registration.Capabilities()));
        }

        [Test]
        public void Initializer_KeepsACustomRegistration()
        {
            var custom = new CustomTransport();
            Func<TransportCapabilities> probe = () => TransportCapabilities.None;
            HttpTransportFactory.Register(() => custom);
            HttpTransportFactory.RegisterCapabilities(probe);

            TransportModuleInitializer.Initialize();

            Assert.That(HttpTransportFactory.Default, Is.SameAs(custom));
            Assert.That(HttpTransportFactory.CreateWithBackend(TlsBackend.Auto), Is.SameAs(custom),
                "the custom factory stays registered");
            Assert.That(custom.DisposeCount, Is.Zero);
        }

        [Test]
        public void Initializer_KeepsATestOverride()
        {
            var fake = new CustomTransport();
            HttpTransportFactory.SetForTesting(fake);

            TransportModuleInitializer.Initialize();

            Assert.That(HttpTransportFactory.Default, Is.SameAs(fake));
        }

        [Test]
        public void InitializerRunningInsideTheCustomFactory_KeepsTheCustomRegistration()
        {
            // A runtime that runs module initializers lazily fires it at the first touch of the
            // Transport assembly, which can be inside the application's own factory.
            var created = 0;
            HttpTransportFactory.Register(() =>
            {
                created++;
                TransportModuleInitializer.Initialize();
                return new CustomTransport();
            });

            var first = HttpTransportFactory.Default;
            var second = HttpTransportFactory.Default;

            Assert.That(first, Is.InstanceOf<CustomTransport>());
            Assert.That(second, Is.SameAs(first), "later reads keep the custom default");
            Assert.That(created, Is.EqualTo(1));
        }

        [Test]
        public void ExplicitEnsureRegistered_StillReplacesACustomRegistration()
        {
            var custom = new CustomTransport();
            HttpTransportFactory.Register(() => custom);

            RawSocketTransport.EnsureRegistered();

            Assert.That(HttpTransportFactory.Default, Is.InstanceOf<RawSocketTransport>());
        }

        private sealed class CustomTransport : IHttpTransport
        {
            public int DisposeCount;

            public Task DispatchAsync(
                UHttpRequest request,
                IHttpHandler handler,
                RequestContext context,
                CancellationToken cancellationToken = default)
            {
                return Task.FromException(new UHttpException(
                    new UHttpError(UHttpErrorType.NetworkError, "not used")));
            }

            public void Dispose()
            {
                DisposeCount++;
            }
        }
    }
}
