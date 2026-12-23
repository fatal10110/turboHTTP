using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1114: a typed text send puts the serializer's UTF-8 bytes on the wire unchanged, without the string send of the
    /// client, and keeps what that send guaranteed: invalid UTF-8 is never sent and the serializer may reuse its buffer.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketTypedSendTests
    {
        private static readonly Uri TestUri = new Uri("ws://localhost/typed-send");

        // Guard only: a failing test ends here instead of hanging.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

        // One to four byte sequences, a NUL and a byte order mark, which a decoder could drop.
        private static readonly byte[] Utf8 = Encoding.UTF8.GetBytes("\uFEFF{\"n\":\"a\u00E9\u20AC\U0001F600\0\"}");

        [Test]
        public void TextPayload_ReachesTheWireUnchanged([Values] bool resilient, [Values] bool empty)
        {
            byte[] payload = empty ? Array.Empty<byte>() : Utf8;
            RunConnected(resilient, null, async (client, peer) =>
            {
                await client.SendAsync("ignored", new BytesSerializer(payload)).ConfigureAwait(false);

                var frame = await peer.ReadFrameAsync(Guard).ConfigureAwait(false);
                Assert.AreEqual(WebSocketOpcode.Text, frame.Opcode);
                Assert.IsTrue(frame.IsFinal);
                CollectionAssert.AreEqual(payload, frame.Payload);
            });
        }

        [Test]
        public void InvalidUtf8_FailsWithSerializationFailed_AndSendsNothing([Values] bool resilient)
        {
            // A lone lead byte, an encoded surrogate and an overlong form.
            var invalid = new[] { new byte[] { 0x61, 0xC3 }, new byte[] { 0xED, 0xA0, 0x80 }, new byte[] { 0xC0, 0x80 } };
            RunConnected(resilient, null, async (client, peer) =>
            {
                foreach (byte[] payload in invalid)
                {
                    var error = await FailureOf(client.SendAsync("ignored", new BytesSerializer(payload)))
                        .ConfigureAwait(false);
                    Assert.AreEqual(WebSocketError.SerializationFailed, (error as WebSocketException)?.Error);
                }

                await client.SendAsync("next").ConfigureAwait(false);
                var frame = await peer.ReadFrameAsync(Guard).ConfigureAwait(false);
                Assert.AreEqual("next", Encoding.UTF8.GetString(frame.Payload), "the first frame the server sees");
            });
        }

        [Test]
        public void SendBeforeConnect_FailsAsTheStringSendDoes([Values] bool resilient)
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer();
                await using var client = CreateClient(resilient, peer);

                var typed = await FailureOf(client.SendAsync("ignored", new BytesSerializer(Utf8))).ConfigureAwait(false);
                var plain = await FailureOf(client.SendAsync("text")).ConfigureAwait(false);

                Assert.IsInstanceOf<InvalidOperationException>(typed);
                Assert.AreEqual(plain.GetType(), typed.GetType());
                Assert.AreEqual(plain.Message, typed.Message);
            });
        }

        [Test]
        public void SerializerBuffer_MayBeReusedWhileTheSendWaits([Values] bool resilient)
        {
            GatedWriteStream stream = null;
            RunConnected(resilient, inner => stream = new GatedWriteStream(inner), async (client, peer) =>
            {
                stream.HoldNextWrite();
                Task first = client.SendAsync("first");
                byte[] buffer = Encoding.UTF8.GetBytes("second");
                Task second = client.SendAsync("ignored", new BytesSerializer(buffer));
                Assert.IsFalse(second.IsCompleted, "Test premise: the typed send waits for the first message.");

                Array.Clear(buffer, 0, buffer.Length);
                stream.Release();
                await Task.WhenAll(first, second).ConfigureAwait(false);

                await peer.ReadFrameAsync(Guard).ConfigureAwait(false);
                var frame = await peer.ReadFrameAsync(Guard).ConfigureAwait(false);
                Assert.AreEqual("second", Encoding.UTF8.GetString(frame.Payload));
            });
        }

        [Test]
        public void ApplicationsOwnClient_StillGetsTheString()
        {
            AssertAsync.Run(async () =>
            {
                using var client = new StringOnlyClient();

                await client.SendAsync("ignored", new BytesSerializer(Utf8)).ConfigureAwait(false);

                CollectionAssert.AreEqual(new[] { Encoding.UTF8.GetString(Utf8) }, client.Sent);
            });
        }

        private static async Task<Exception> FailureOf(Task task)
        {
            try
            {
                await task.ConfigureAwait(false);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        private static IWebSocketClient CreateClient(bool resilient, IWebSocketTransport transport)
        {
            return resilient ? new ResilientWebSocketClient(transport) : (IWebSocketClient)new WebSocketClient(transport);
        }

        private static void RunConnected(
            bool resilient,
            Func<Stream, Stream> wrapStream,
            Func<IWebSocketClient, InMemoryWebSocketPeer, Task> test)
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer(wrapStream);
                await using var client = CreateClient(resilient, peer);
                await client.ConnectAsync(TestUri, WebSocketReceiveBackpressureTests.CreateOptions(capacity: 4), CancellationToken.None)
                    .ConfigureAwait(false);
                try
                {
                    await test(client, peer).ConfigureAwait(false);
                }
                finally
                {
                    client.Abort();
                }
            });
        }

        /// <summary>Holds one write until <see cref="Release"/>, then passes it on.</summary>
        private sealed class GatedWriteStream : DelegatingClientStream
        {
            private readonly TaskCompletionSource<bool> _gate =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _hold;

            public GatedWriteStream(Stream inner)
                : base(inner)
            {
            }

            public void HoldNextWrite() => Volatile.Write(ref _hold, 1);

            public void Release() => _gate.TrySetResult(true);

            public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                if (Interlocked.Exchange(ref _hold, 0) != 0)
                    await _gate.Task.ConfigureAwait(false);

                await base.WriteAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
            }
        }

        private sealed class BytesSerializer : IWebSocketMessageSerializer<string>
        {
            private readonly byte[] _payload;

            public BytesSerializer(byte[] payload) => _payload = payload;

            public WebSocketOpcode MessageType => WebSocketOpcode.Text;

            public ReadOnlyMemory<byte> Serialize(string message) => _payload;

            public string Deserialize(WebSocketMessage raw) => raw.Text;
        }

        /// <summary>An IWebSocketClient written against the public interface only.</summary>
        private sealed class StringOnlyClient : IWebSocketClient
        {
            public readonly List<string> Sent = new List<string>();

#pragma warning disable CS0067 // required by the interface, not raised by this fake
            public event Action OnConnected;
            public event Action<WebSocketMessage> OnMessage;
            public event Action<WebSocketException> OnError;
            public event Action<WebSocketCloseCode, string> OnClosed;
            public event Action<WebSocketMetrics> OnMetricsUpdated;
            public event Action<ConnectionQuality> OnConnectionQualityChanged;
#pragma warning restore CS0067

            public WebSocketState State => WebSocketState.Open;
            public string SubProtocol => null;
            public WebSocketMetrics Metrics => default;
            public WebSocketHealthSnapshot Health => WebSocketHealthSnapshot.Unknown;

            public Task SendAsync(string message, CancellationToken ct = default)
            {
                Sent.Add(message);
                return Task.CompletedTask;
            }

            public Task ConnectAsync(Uri uri, CancellationToken ct = default) => throw new NotSupportedException();

            public Task ConnectAsync(Uri uri, WebSocketConnectionOptions options, CancellationToken ct = default) =>
                throw new NotSupportedException();

            public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default) => throw new NotSupportedException();

            public Task SendAsync(byte[] data, CancellationToken ct = default) => throw new NotSupportedException();

            public ValueTask<WebSocketMessage> ReceiveAsync(CancellationToken ct = default) => throw new NotSupportedException();

            public IAsyncEnumerable<WebSocketMessage> ReceiveAllAsync(CancellationToken ct = default) =>
                throw new NotSupportedException();

            public Task CloseAsync(
                WebSocketCloseCode code = WebSocketCloseCode.NormalClosure,
                string reason = null,
                CancellationToken ct = default) => throw new NotSupportedException();

            public void Abort()
            {
            }

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => default;
        }
    }
}
