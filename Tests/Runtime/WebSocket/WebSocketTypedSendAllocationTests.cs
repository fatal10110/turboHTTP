#if NETCOREAPP
using System;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1114: heap bytes of one typed text send whose stream write is pending. The serializer returns a prebuilt payload,
    /// so everything counted is the send path's: a string decoded from the payload would add two bytes per character.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketTypedSendAllocationTests
    {
        // .NET 8, package compiled without optimization as the engine-free harness does: 1016 bytes for both sizes, before
        // #1114 5144 and 17432.
        private const int MaxBytesPerSend = 1100;

        [Test]
        public void TypedTextSend_AllocatesNothingProportionalToTheMessage([Values(2048, 8192)] int payloadBytes)
        {
            var serializer = new PrebuiltTextSerializer(Encoding.UTF8.GetBytes(new string('x', payloadBytes)));

            WebSocketSendAllocationTests.RunConnected((client, stream) =>
            {
                stream.HoldWrites();
                long bytes = ThreadAllocations.PerRun(() =>
                {
                    Task pending = client.SendAsync("ignored", serializer);
                    if (pending.IsCompleted)
                        throw new InvalidOperationException("Test premise: the send waits for its stream write.");

                    stream.CompleteWrite();
                    if (!pending.IsCompletedSuccessfully)
                        throw new InvalidOperationException("Test premise: completing the write completes the send.");
                });

                TestContext.WriteLine($"[#1114] typed text send of {payloadBytes} bytes, pending write: {bytes} heap bytes");
                Assert.LessOrEqual(bytes, MaxBytesPerSend, "heap bytes per typed send");
            });
        }

        private sealed class PrebuiltTextSerializer : IWebSocketMessageSerializer<string>
        {
            private readonly byte[] _payload;

            public PrebuiltTextSerializer(byte[] payload) => _payload = payload;

            public WebSocketOpcode MessageType => WebSocketOpcode.Text;

            public ReadOnlyMemory<byte> Serialize(string message) => _payload;

            public string Deserialize(WebSocketMessage raw) => raw.Text;
        }
    }
}
#endif
