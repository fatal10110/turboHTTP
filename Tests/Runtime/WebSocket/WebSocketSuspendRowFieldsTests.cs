using System.Reflection;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// The suspend row of the player smoke (Tools~/unity/player-smoke/TurboHttpSuspendRow.cs) reads the keep-alive
    /// counters by reflection and prints "unknown" when a field is gone. A rename fails here instead (#1133).
    /// </summary>
    [TestFixture]
    public sealed class WebSocketSuspendRowFieldsTests
    {
        [Test]
        public void KeepAliveFields_AreWhereTheSuspendRowReadsThem()
        {
            const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;

            var connection = typeof(WebSocketClient).GetField("_connection", instance);
            Assert.IsNotNull(connection);
            var monitor = connection.FieldType.GetField("_keepAlive", instance);
            Assert.IsNotNull(monitor);

            Assert.AreEqual(typeof(long), monitor.FieldType.GetField("_pongGraceWaits", instance)?.FieldType);
            Assert.AreEqual(typeof(long), monitor.FieldType.GetField("_livenessExtensions", instance)?.FieldType);
            Assert.AreEqual(
                typeof(long),
                monitor.FieldType.GetField("s_applicationResumedTimestamp", BindingFlags.Static | BindingFlags.NonPublic)?.FieldType);
        }
    }
}
