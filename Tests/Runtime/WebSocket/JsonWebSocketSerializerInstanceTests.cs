using System;
using System.Text;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.JSON;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>#1114: a <see cref="JsonWebSocketSerializer{T}"/> with a serializer of its own never uses the registered one.</summary>
    [TestFixture]
    public sealed class JsonWebSocketSerializerInstanceTests
    {
        private sealed class Dto
        {
            public string Name;
        }

        // With no bridge at all, any use of the registered serializer fails the test.
        [SetUp]
        public void SetUp() => ProjectJsonBridge.Reset();

        [TearDown]
        public void TearDown() => JsonModuleRegistration.EnsureRegistered();

        [Test]
        public void GivenSerializer_IsUsedInBothDirections_WithNoneRegistered()
        {
            var serializer = new JsonWebSocketSerializer<Dto>(
                message => "{\"own\":\"" + message.Name + "\"}",
                json => new Dto { Name = json });

            byte[] payload = serializer.Serialize(new Dto { Name = "\u00E9" }).ToArray();
            Dto received = serializer.Deserialize(Text("{\"own\":1}"));

            Assert.AreEqual("{\"own\":\"\u00E9\"}", Encoding.UTF8.GetString(payload));
            Assert.AreEqual("{\"own\":1}", received.Name);
        }

        [Test]
        public void GivenSerializer_FailuresAndNulls_BehaveAsWithTheRegisteredOne()
        {
            var failure = new FormatException("stub");
            var failing = new JsonWebSocketSerializer<Dto>(_ => throw failure, _ => throw failure);
            var nulls = new JsonWebSocketSerializer<Dto>(_ => null, _ => null);

            var send = Assert.Throws<WebSocketException>(() => failing.Serialize(new Dto()));
            var receive = Assert.Throws<WebSocketException>(() => failing.Deserialize(Text("{}")));

            Assert.AreEqual(WebSocketError.SerializationFailed, send.Error);
            Assert.AreSame(failure, send.InnerException);
            Assert.AreEqual(WebSocketError.SerializationFailed, receive.Error);
            Assert.AreSame(failure, receive.InnerException);
            Assert.AreEqual(0, nulls.Serialize(new Dto()).Length);
            Assert.IsNull(nulls.Deserialize(Text("null")));
        }

        [Test]
        public void MissingFunction_IsRejected()
        {
            Assert.Throws<ArgumentNullException>(() => new JsonWebSocketSerializer<Dto>(null, _ => null));
            Assert.Throws<ArgumentNullException>(() => new JsonWebSocketSerializer<Dto>(_ => null, null));
        }

        private static WebSocketMessage Text(string text)
        {
            return new WebSocketMessage(WebSocketMessageType.Text, null, 0, text, returnToPool: false);
        }
    }
}
