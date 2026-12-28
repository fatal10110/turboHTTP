using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// The caller's cancel, the request timeout and the transport's dispose each keep their own error on a reused
    /// connection, in every phase around the first-byte bound that shares the request's token source (#823):
    /// while it is armed, on the retry after it expired, and once the first byte arrived.
    /// </summary>
    [TestFixture]
    public class ReusedConnectionCancelCauseTests
    {
        public enum Cause
        {
            CallerCancel,
            RequestTimeout,
            TransportDispose
        }

        // Guard only: never synchronizes a test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan NeverFires = TimeSpan.FromMinutes(10);
        // A request timeout that fires, but not before the request head reached the server on a loaded machine.
        private static readonly TimeSpan HeadArrives = TimeSpan.FromSeconds(2);

        [Test]
        public void WhileTheBoundIsArmed_EachCauseKeepsItsErrorAndIsNotRetried([Values] Cause cause)
        {
            AssertAsync.Run(async () =>
            {
                using var exchange = await WarmExchange.StartAsync(NeverFires);

                var send = exchange.Send(cause, HeadArrives);
                await ReadHeadAsync(exchange.First);
                exchange.Trigger(cause);

                AssertCause(cause, await CaptureAsync(send));
                Assert.IsFalse(exchange.HasPendingConnection, "only a silent connection is retried");
            }, Guard);
        }

        [Test]
        public void OnTheRetryAfterTheBoundExpired_EachCauseKeepsItsError([Values] Cause cause)
        {
            AssertAsync.Run(async () =>
            {
                using var exchange = await WarmExchange.StartAsync(TimeSpan.FromMilliseconds(100));

                var send = exchange.Send(cause, HeadArrives);
                await ReadHeadAsync(exchange.First); // silent, so the bound expires
                using var retry = await exchange.AcceptAsync();
                await ReadHeadAsync(retry);
                Assert.IsFalse(send.IsCompleted, "the retry waits for its response");
                exchange.Trigger(cause);

                AssertCause(cause, await CaptureAsync(send));
                Assert.IsFalse(exchange.HasPendingConnection, "the request is not sent a third time");
            }, Guard);
        }

        [Test]
        public void AfterTheFirstByte_EachCauseKeepsItsError([Values] Cause cause)
        {
            AssertAsync.Run(async () =>
            {
                using var exchange = await WarmExchange.StartAsync(NeverFires);

                var send = exchange.Send(cause, HeadArrives);
                await ReadHeadAsync(exchange.First);
                await SendAsync(exchange.First, "HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\nab");
                exchange.Trigger(cause);

                AssertCause(cause, await CaptureAsync(send));
                Assert.IsFalse(exchange.HasPendingConnection, "a started response is not repeated");
            }, Guard);
        }

        [Test]
        public void OnTheRetryAfterTheBoundExpired_TheBodyIsReadUnderTheRenewedToken()
        {
            AssertAsync.Run(async () =>
            {
                using var exchange = await WarmExchange.StartAsync(TimeSpan.FromMilliseconds(100));

                var send = exchange.Send(Cause.CallerCancel, NeverFires);
                await ReadHeadAsync(exchange.First); // silent, so the bound expires
                using var retry = await exchange.AcceptAsync();
                await ReadHeadAsync(retry);
                await SendAsync(retry, "HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\nab");
                await SendAsync(retry, "cd");

                using var response = await send;
                Assert.AreEqual("abcd", response.GetBodyAsString());
            }, Guard);
        }

        private static void AssertCause(Cause cause, Exception failure)
        {
            if (cause == Cause.CallerCancel)
            {
                Assert.IsInstanceOf<OperationCanceledException>(failure, failure?.ToString());
                return;
            }

            Assert.IsInstanceOf<UHttpException>(failure, failure?.ToString());
            Assert.AreEqual(
                cause == Cause.RequestTimeout ? UHttpErrorType.Timeout : UHttpErrorType.NetworkError,
                ((UHttpException)failure).HttpError.Type,
                failure.ToString());
        }

        private static async Task<Exception> CaptureAsync(Task task)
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

        private static async Task ReadHeadAsync(TcpClient peer)
        {
            var stream = peer.GetStream();
            var head = new StringBuilder();
            var one = new byte[1];
            while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (await stream.ReadAsync(one, 0, 1) == 0)
                    throw new IOException("The client closed the connection.");
                head.Append((char)one[0]);
            }
        }

        private static Task SendAsync(TcpClient peer, string ascii)
        {
            var bytes = Encoding.ASCII.GetBytes(ascii);
            return peer.GetStream().WriteAsync(bytes, 0, bytes.Length);
        }

        /// <summary>A client whose one pooled connection already answered a request, and the peer the test drives.</summary>
        private sealed class WarmExchange : IDisposable
        {
            private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
            private readonly CancellationTokenSource _caller = new CancellationTokenSource();
            private readonly RawSocketTransport _transport;
            private readonly UHttpClient _client;

            private WarmExchange(TimeSpan firstByteBound)
            {
                _listener.Start();
                _transport = new RawSocketTransport(new TcpConnectionPool(
                    maxConnectionsPerHost: 1, reusedConnectionFirstByteTimeout: firstByteBound));
                _client = new UHttpClient(new UHttpClientOptions
                {
                    AllowCleartext = true,
                    Transport = _transport,
                    DisposeTransport = false
                });
            }

            internal TcpClient First { get; private set; }

            internal bool HasPendingConnection => _listener.Pending();

            private string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";

            internal static async Task<WarmExchange> StartAsync(TimeSpan firstByteBound)
            {
                var exchange = new WarmExchange(firstByteBound);
                var warmUp = exchange._client.Get(exchange.Url).SendBufferedAsync().AsTask();
                exchange.First = await exchange.AcceptAsync();
                await ReadHeadAsync(exchange.First);
                await SendAsync(exchange.First, "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n");
                using (await warmUp)
                    return exchange;
            }

            internal Task<TcpClient> AcceptAsync() => _listener.AcceptTcpClientAsync();

            internal Task<UHttpResponse> Send(Cause cause, TimeSpan timeout) =>
                _client.Get(Url)
                    .WithTimeout(cause == Cause.RequestTimeout ? timeout : NeverFires)
                    .SendBufferedAsync(_caller.Token)
                    .AsTask();

            /// <summary>Fires the cause; the request timeout fires on its own.</summary>
            internal void Trigger(Cause cause)
            {
                if (cause == Cause.CallerCancel)
                    _caller.Cancel();
                else if (cause == Cause.TransportDispose)
                    _transport.Dispose();
            }

            public void Dispose()
            {
                _client.Dispose();
                _transport.Dispose();
                First?.Close();
                _listener.Stop();
                _caller.Dispose();
            }
        }
    }
}
