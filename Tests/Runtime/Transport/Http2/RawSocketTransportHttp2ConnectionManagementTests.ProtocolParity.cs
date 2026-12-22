using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #730: the same exchange over HTTP/1.1 and HTTP/2 (one transport, a 200 whose body never comes)
    /// identifies the client with the same User-Agent and ends in the same timeout error.
    /// </summary>
    public partial class RawSocketTransportHttp2ConnectionManagementTests
    {
        [Test]
        public void StalledBody_Http11AndHttp2_SameUserAgentAndSameTimeoutError()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = new Harness();

                var http2UserAgent = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                harness.AddIdleConnection(async (codec, ct) =>
                {
                    while (true)
                    {
                        var frame = await codec.ReadFrameAsync(16384, ct);
                        if (frame.Type != Http2FrameType.Headers)
                            continue;

                        foreach (var (name, value) in new HpackDecoder().Decode(frame.Payload, 0, frame.Length))
                        {
                            if (name == "user-agent")
                                http2UserAgent.TrySetResult(value);
                        }

                        await WriteResponseHeadersAsync(codec, frame.StreamId, ct);
                    }
                }, cts.Token);

                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                try
                {
                    var http11Server = ServeStalledHttp11BodyAsync(listener);
                    int http11Port = ((IPEndPoint)listener.LocalEndpoint).Port;

                    using var client = new UHttpClient(new UHttpClientOptions
                    {
                        Transport = harness.Transport,
                        DisposeTransport = false,
                        AllowCleartext = true
                    });

                    var http2 = await TimeOutAsync(client, $"https://{Host}:{Port}/stall", cts.Token);
                    var http11 = await TimeOutAsync(client, $"http://127.0.0.1:{http11Port}/stall", cts.Token);

                    Assert.AreEqual(UHttpErrorType.Timeout, http11.Type);
                    Assert.AreEqual("Request timed out after 1s", http11.Message);
                    Assert.AreEqual(http11.Type, http2.Type);
                    Assert.AreEqual(http11.Message, http2.Message);

                    using var peer = await http11Server;
                    StringAssert.Contains("\r\nUser-Agent: TurboHTTP/1.0\r\n", peer.RequestHead);
                    Assert.AreEqual("TurboHTTP/1.0", await http2UserAgent.Task);
                }
                finally
                {
                    listener.Stop();
                }
            });
        }

        private static async Task<UHttpError> TimeOutAsync(UHttpClient client, string url, CancellationToken ct)
        {
            // Buffered, so the request deadline covers the body too.
            var failure = await CaptureAsync(
                () => client.SendBufferedAsync(client.Get(url).WithTimeout(TimeSpan.FromSeconds(1)), ct));
            Assert.IsInstanceOf<UHttpException>(failure, failure?.ToString());
            return ((UHttpException)failure).HttpError;
        }

        /// <summary>Reads one request head and answers with a response head only; the caller closes the peer.</summary>
        private static async Task<StalledHttp11Peer> ServeStalledHttp11BodyAsync(TcpListener listener)
        {
            var socket = await listener.AcceptTcpClientAsync();
            var stream = socket.GetStream();
            var head = new StringBuilder();
            var buffer = new byte[1024];
            while (head.ToString().IndexOf("\r\n\r\n", StringComparison.Ordinal) < 0)
            {
                int read = await stream.ReadAsync(buffer, 0, buffer.Length);
                if (read == 0)
                    break;
                head.Append(Encoding.ASCII.GetString(buffer, 0, read));
            }

            var response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 10\r\n\r\n");
            await stream.WriteAsync(response, 0, response.Length);
            return new StalledHttp11Peer(socket, head.ToString());
        }

        private sealed class StalledHttp11Peer : IDisposable
        {
            private readonly TcpClient _socket;

            public StalledHttp11Peer(TcpClient socket, string requestHead)
            {
                _socket = socket;
                RequestHead = requestHead;
            }

            public string RequestHead { get; }

            public void Dispose() => _socket.Dispose();
        }
    }
}
