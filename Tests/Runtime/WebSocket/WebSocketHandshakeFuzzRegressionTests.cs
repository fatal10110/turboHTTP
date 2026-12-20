using System;
using System.IO;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// Fixed-seed mutation tests for WebSocketHandshakeValidator, the server's opening-handshake response
    /// (RFC 6455 Sections 4.1, 4.2.2), the Unity mirror of the <c>ws-handshake</c> target in
    /// Tools~/fuzz/Targets.cs (#901). Every failure is a result, so no exception may escape; a success that
    /// is not a 101, a sub-protocol the client did not offer or an error body past its bound is a defect.
    /// </summary>
    [TestFixture]
    public class WebSocketHandshakeFuzzRegressionTests
    {
        private const int Iterations = 2000;
        private const int MaxLength = 2048;
        private const int MaxErrorBodyBytes = 1024;

        // RFC 6455 Section 4.2.2 example: this key's accept value is s3pPLMBiTxaQ9kYGzzVZhOxYgmo=.
        private const string ClientKey = "dGhlIHNhbXBsZSBub25jZQ==";
        private const string Ok = "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: s3pPLMBiTxaQ9kYGzzVZhOxYgmo=\r\n";
        private static readonly string[] SubProtocols = { "chat", "superchat" };

        private static readonly byte[][] Seeds =
        {
            SeededMutator.Ascii(Ok + "\r\n"),
            SeededMutator.Ascii(Ok + "Sec-WebSocket-Protocol: chat\r\n\r\n"),
            SeededMutator.Ascii(Ok + "Sec-WebSocket-Protocol: other\r\n\r\n"),
            SeededMutator.Ascii("HTTP/1.1 100 Continue\r\n\r\n" + Ok + "\r\n"),
            SeededMutator.Ascii("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket, foo\r\nConnection: keep-alive, Upgrade\r\nSec-WebSocket-Accept:  s3pPLMBiTxaQ9kYGzzVZhOxYgmo= \r\n\r\n"),
            SeededMutator.Ascii(Ok + "X-Info: a\r\n folded: b\r\n\r\n"),
            SeededMutator.Ascii("HTTP/1.1 401 Unauthorized\r\nWWW-Authenticate: Basic realm=\"ws\"\r\nContent-Length: 5\r\n\r\nnope!"),
            SeededMutator.Ascii("HTTP/1.1 403 Forbidden\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n0\r\n\r\n"),
        };

        [Test]
        public void ValidateAsync_MutatedResponses_ReturnBoundedResults()
        {
            AssertAsync.Run(() => SeededMutator.RunAsync("ws-handshake", 901, Iterations, MaxLength, Seeds, async data =>
            {
                using (var stream = new MemoryStream(data, writable: false))
                {
                    var request = new WebSocketHandshakeRequest(
                        new Uri("wss://fuzz.test/chat"), ClientKey, "/chat", "fuzz.test", SubProtocols, Array.Empty<byte>());
                    var result = await WebSocketHandshakeValidator.ValidateAsync(
                        stream, request, CancellationToken.None, 8 * 1024, MaxErrorBodyBytes);

                    Assert.IsNotNull(result);
                    if (result.Success)
                    {
                        Assert.AreEqual(101, result.StatusCode);
                        if (result.NegotiatedSubProtocol != null)
                            Assert.Contains(result.NegotiatedSubProtocol, SubProtocols);
                    }

                    if (result.ErrorBody != null)
                        Assert.LessOrEqual(result.ErrorBody.Length, MaxErrorBodyBytes);
                }
            }));
        }
    }
}
