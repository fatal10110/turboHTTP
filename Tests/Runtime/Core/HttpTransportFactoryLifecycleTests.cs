using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// The factory owns the default its registered factory created: replacing it disposes it (#528),
    /// and a factory exception is not cached, so a later read can succeed (#526).
    /// </summary>
    [TestFixture]
    public class HttpTransportFactoryLifecycleTests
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
        public void Register_DisposesTheCreatedDefault()
        {
            var created = new DisposeCountingTransport();
            HttpTransportFactory.Register(() => created);
            Assert.That(HttpTransportFactory.Default, Is.SameAs(created), "precondition");

            var next = new DisposeCountingTransport();
            HttpTransportFactory.Register(() => next);

            Assert.That(created.DisposeCount, Is.EqualTo(1), "the replaced created default is disposed once");
            Assert.That(HttpTransportFactory.Default, Is.SameAs(next));
            Assert.That(next.DisposeCount, Is.Zero);
        }

        [Test]
        public void Register_DoesNotCreateAnUnreadDefault()
        {
            var created = 0;
            HttpTransportFactory.Register(() =>
            {
                created++;
                return new DisposeCountingTransport();
            });

            HttpTransportFactory.Register(() => new DisposeCountingTransport());

            Assert.That(created, Is.Zero, "a default nobody read is not created just to be disposed");
        }

        [Test]
        public void EveryRegisterOverload_DisposesTheCreatedDefault()
        {
            var first = RegisterAndCreate();
            HttpTransportFactory.Register(() => new DisposeCountingTransport(), _ => null);
            Assert.That(first.DisposeCount, Is.EqualTo(1), "Register(factory, backendFactory)");

            var second = RegisterAndCreate();
            HttpTransportFactory.Register(
                () => new DisposeCountingTransport(),
                null,
                (Func<TlsBackend, ConnectionPoolOptions, Http2Options, IHttpTransport>)null);
            Assert.That(second.DisposeCount, Is.EqualTo(1), "Register with the advanced factory");

            var third = RegisterAndCreate();
            HttpTransportFactory.Register(
                () => new DisposeCountingTransport(),
                null,
                (Func<TlsBackend, ConnectionPoolOptions, Http2Options, StreamingOptions, IHttpTransport>)null);
            Assert.That(third.DisposeCount, Is.EqualTo(1), "Register with the streaming factory");
        }

        [Test]
        public void SetForTesting_DisposesTheCreatedDefault_ButNeverTheTestTransport()
        {
            var created = RegisterAndCreate();
            var fake = new DisposeCountingTransport();

            HttpTransportFactory.SetForTesting(fake);

            Assert.That(created.DisposeCount, Is.EqualTo(1), "the factory-created default is disposed");
            Assert.That(HttpTransportFactory.Default, Is.SameAs(fake));

            HttpTransportFactory.SetForTesting(new DisposeCountingTransport());
            HttpTransportFactory.Reset();
            Assert.That(fake.DisposeCount, Is.Zero, "a SetForTesting transport stays owned by its caller");
        }

        [Test]
        public void SetForTesting_TheCreatedDefault_PinsItWithoutDisposing()
        {
            var created = new DisposeCountingTransport();
            HttpTransportFactory.Register(() => created);
            var live = HttpTransportFactory.Default;
            Assert.That(live, Is.SameAs(created), "precondition");

            HttpTransportFactory.SetForTesting(live);

            Assert.That(created.DisposeCount, Is.Zero, "the pinned default passes to the caller, not disposed");
            Assert.That(HttpTransportFactory.Default, Is.SameAs(created));

            HttpTransportFactory.Reset();
            Assert.That(created.DisposeCount, Is.Zero, "a SetForTesting transport stays owned by its caller");
        }

        [Test]
        public void Reset_DisposesTheCreatedDefault()
        {
            var created = RegisterAndCreate();

            HttpTransportFactory.Reset();

            Assert.That(created.DisposeCount, Is.EqualTo(1));
            Assert.Throws<InvalidOperationException>(() => _ = HttpTransportFactory.Default);

            HttpTransportFactory.Reset();
            Assert.That(created.DisposeCount, Is.EqualTo(1), "never disposed twice");
        }

        [Test]
        public void Replacing_AfterDetachCreatedDefault_DoesNotDisposeAgain()
        {
            var created = RegisterAndCreate();

            HttpTransportFactory.DetachCreatedDefault()?.Dispose();
            HttpTransportFactory.Register(() => new DisposeCountingTransport());

            Assert.That(created.DisposeCount, Is.EqualTo(1), "the bootstrap's detach-then-register disposes once");
        }

        [Test]
        public void Replacing_WhenDisposeThrows_StillRegisters()
        {
            var created = new DisposeCountingTransport { ThrowOnDispose = true };
            HttpTransportFactory.Register(() => created);
            _ = HttpTransportFactory.Default;
            var next = new DisposeCountingTransport();

            Assert.DoesNotThrow(() => HttpTransportFactory.Register(() => next));

            Assert.That(created.DisposeCount, Is.EqualTo(1));
            Assert.That(HttpTransportFactory.Default, Is.SameAs(next));
        }

        [Test]
        public void Default_AfterAFailedCreation_RunsTheFactoryAgain()
        {
            var calls = 0;
            var transport = new DisposeCountingTransport();
            HttpTransportFactory.Register(() =>
            {
                calls++;
                if (calls == 1)
                    throw new InvalidOperationException("transient factory failure");
                return transport;
            });

            var ex = Assert.Throws<InvalidOperationException>(() => _ = HttpTransportFactory.Default);
            Assert.That(ex.Message, Is.EqualTo("transient factory failure"));

            Assert.That(HttpTransportFactory.Default, Is.SameAs(transport), "the exception is not cached");
            Assert.That(HttpTransportFactory.Default, Is.SameAs(transport), "the created default is kept");
            Assert.That(calls, Is.EqualTo(2));
        }

        [Test]
        public void Default_ReadInsideTheFactory_Throws_InsteadOfRecursing()
        {
            HttpTransportFactory.Register(() => HttpTransportFactory.Default);

            Assert.Throws<InvalidOperationException>(() => _ = HttpTransportFactory.Default);
        }

        private static DisposeCountingTransport RegisterAndCreate()
        {
            var created = new DisposeCountingTransport();
            HttpTransportFactory.Register(() => created);
            Assert.That(HttpTransportFactory.Default, Is.SameAs(created), "precondition");
            return created;
        }

        private sealed class DisposeCountingTransport : IHttpTransport
        {
            public int DisposeCount;
            public bool ThrowOnDispose;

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
                if (ThrowOnDispose)
                    throw new InvalidOperationException("dispose failed");
            }
        }
    }
}
