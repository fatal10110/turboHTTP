using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.WebSocket;
using TurboHTTP.WebSocket.Transport;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1159: the factory keeps the built-in default (set by <see cref="RawSocketWebSocketTransport.EnsureRegistered"/>
    /// and the startup bootstrap) apart from the application's override (<see cref="WebSocketTransportFactory.Register"/>),
    /// so a custom factory survives a later bootstrap, as on a play-mode entry without a domain reload.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketTransportFactoryDefaultSlotTests
    {
        [SetUp]
        public void SetUp()
        {
            WebSocketTransportFactory.Reset();
        }

        // The factory is process-wide: leave the registration play-mode entry produced.
        [TearDown]
        public void TearDown()
        {
            WebSocketTransportFactory.Reset();
            RawSocketWebSocketTransport.EnsureRegistered();
        }

        [Test]
        public void Override_SurvivesEnsureRegistered()
        {
            var custom = new StubTransport();
            WebSocketTransportFactory.Register(_ => custom);

            RawSocketWebSocketTransport.EnsureRegistered();

            Assert.AreSame(custom, WebSocketTransportFactory.Create());
        }

        [Test]
        public void Override_RegisteredAfterTheDefault_Wins()
        {
            RawSocketWebSocketTransport.EnsureRegistered();
            var custom = new StubTransport();
            WebSocketTransportFactory.Register(_ => custom);

            Assert.AreSame(custom, WebSocketTransportFactory.Create());
        }

        [Test]
        public void DefaultOnly_CreatesTheRawSocketTransport()
        {
            RawSocketWebSocketTransport.EnsureRegistered();

            using var transport = WebSocketTransportFactory.Create();
            Assert.That(transport, Is.InstanceOf<RawSocketWebSocketTransport>());
        }

        [Test]
        public void Register_LastOverrideWins()
        {
            var first = new StubTransport();
            var second = new StubTransport();
            WebSocketTransportFactory.Register(_ => first);
            WebSocketTransportFactory.Register(_ => second);

            Assert.AreSame(second, WebSocketTransportFactory.Create());
        }

        [Test]
        public void Reset_ClearsBothSlots()
        {
            RawSocketWebSocketTransport.EnsureRegistered();
            WebSocketTransportFactory.Register(_ => new StubTransport());

            WebSocketTransportFactory.Reset();

            Assert.Throws<InvalidOperationException>(() => WebSocketTransportFactory.Create());
        }

        [Test]
        public void Register_Null_Throws()
        {
            Assert.Throws<ArgumentNullException>(() => WebSocketTransportFactory.Register(null));
        }

        private sealed class StubTransport : IWebSocketTransport
        {
            public Task<Stream> ConnectAsync(Uri uri, WebSocketConnectionOptions options, CancellationToken ct) =>
                Task.FromException<Stream>(new IOException("stub transport"));

            public void Dispose()
            {
            }
        }
    }
}
