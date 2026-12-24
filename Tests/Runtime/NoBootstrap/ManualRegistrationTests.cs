using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.JSON;
using TurboHTTP.Transport;
#if UNITY_ANDROID || UNITY_EDITOR
using TurboHTTP.Unity.Mobile.Android;
#endif
using TurboHTTP.WebSocket;
using TurboHTTP.WebSocket.Transport;

namespace TurboHTTP.Tests.NoBootstrap
{
    /// <summary>
    /// The registrations a project makes itself when TURBOHTTP_NO_BOOTSTRAP leaves TurboHTTP.Complete out
    /// (#874, #1094). This assembly references neither TurboHTTP.Complete nor the runtime tests and has no
    /// InternalsVisibleTo grant, so it compiles only while those calls are public and enough. The
    /// editor-no-bootstrap shadow variant builds it with the define. Every call is idempotent, so the tests
    /// also hold in a default project, where TurboHTTP.Complete made the same registrations at startup.
    /// </summary>
    [TestFixture]
    public class ManualRegistrationTests
    {
        [SetUp]
        public void RegisterLikeAnOptedOutProject()
        {
            RawSocketTransport.EnsureRegistered();
            RawSocketWebSocketTransport.EnsureRegistered();
            JsonModuleRegistration.EnsureRegistered();
#if UNITY_ANDROID || UNITY_EDITOR
            AndroidCleartextTrafficPolicy.EnsureRegistered();
#endif
        }

        [Test]
        public void HttpClient_UsesTheRawSocketTransport()
        {
            using (var client = new UHttpClient())
                Assert.That(client.Transport, Is.InstanceOf<RawSocketTransport>());
        }

        [Test]
        public void WebSocketFactory_CreatesTheRawSocketTransport()
        {
            using (var transport = WebSocketTransportFactory.Create())
                Assert.That(transport, Is.InstanceOf<RawSocketWebSocketTransport>());
        }

        [Test]
        public void WebSocketJson_FindsTheRegisteredBridge()
        {
            var serializer = new JsonWebSocketSerializer<Dictionary<string, object>>();
            var payload = serializer.Serialize(new Dictionary<string, object> { ["name"] = "value" });
            Assert.That(System.Text.Encoding.UTF8.GetString(payload.ToArray()), Is.EqualTo("{\"name\":\"value\"}"));
        }

#if TURBOHTTP_NO_BOOTSTRAP
        [Test]
        public void Define_LeavesTurboHttpCompleteOut()
        {
            var loaded = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetName().Name).ToArray();
            CollectionAssert.DoesNotContain(loaded, "TurboHTTP.Complete");
        }
#endif

#if UNITY_ANDROID && !UNITY_EDITOR
        [Test]
        public void AndroidPlayer_HasACleartextPolicy()
        {
            Assert.That(CleartextTrafficPolicy.PlatformPolicy, Is.Not.Null);
        }
#endif
    }
}
