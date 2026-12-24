using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// #583: an HTTP/1.1 streaming response dropped mid-body without Dispose must not keep its
    /// connection lease, and with it the per-host permit, forever. After MaxConnectionsPerHost
    /// dropped responses to one host, every finalized one has given its permit to a further request.
    /// </summary>
    [TestFixture]
    public class DroppedStreamingResponsePermitTests
    {
        // Also the number of dropped responses: only this many can hold a permit at once. A conservative
        // collector may keep a few of them alive through stale references, not all of them (#1326).
        private const int MaxConnectionsPerHost = 16;

        private const int MaxCollectionRounds = 5;

        [SetUp]
        public void SetUp()
        {
            // Keeps the deliberate leak below out of the run log, where it would look like a real one.
            TurboDiagnostics.SetSink(_ => { });
        }

        [TearDown]
        public void TearDown()
        {
            TurboDiagnostics.ResetSink();
        }

        [Test]
        public void DroppedMidBodyResponses_ReleaseTheirPerHostPermits()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new HoldingServer();
                var pool = new TcpConnectionPool(maxConnectionsPerHost: MaxConnectionsPerHost);
                using var client = new UHttpClient(new UHttpClientOptions
                {
                    AllowCleartext = true,
                    Transport = new RawSocketTransport(pool),
                    DisposeTransport = true
                });
                var url = $"http://127.0.0.1:{server.Port}/";

                // Every permit is now held by a response whose body is still open on the server side.
                var dropped = DropStreamingResponsesOnOwnThread(client, url, MaxConnectionsPerHost);
                var open = new List<UHttpStreamingResponse>();
                try
                {
                    int finalized = await CollectAsync(dropped);
                    if (finalized == 0)
                        Assert.Inconclusive("The collector kept every dropped response reachable, so no finalizer ran and there is nothing to test (#1326).");

                    // The server never completes a body, so each of these requests needs a permit of its own,
                    // and the finalized responses are the only ones that can have released any.
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    while (open.Count < finalized)
                    {
                        try
                        {
                            open.Add(await client.SendStreamingAsync(new UHttpRequest(HttpMethod.GET, new Uri(url)), cts.Token));
                        }
                        catch (Exception ex) when (ex is OperationCanceledException || ex is UHttpException)
                        {
                            Assert.Fail($"{finalized} dropped responses were finalized but only {open.Count} per-host permits were released (#583): {ex.GetType().Name}: {ex.Message}");
                        }

                        Assert.That(open[open.Count - 1].StatusCode, Is.EqualTo(HttpStatusCode.OK));
                    }
                }
                finally
                {
                    foreach (var response in open)
                        response.Dispose();

                    // Instances a conservative stack scan kept alive are disposed here.
                    foreach (var reference in dropped)
                        (reference.Target as UHttpStreamingResponse)?.Dispose();
                }
            });
        }

        /// <summary>
        /// Drops the responses on a thread that has ended when this returns: a conservative collector scans
        /// the stack and registers of every live thread, and this one's are gone (#1326).
        /// </summary>
        private static WeakReference[] DropStreamingResponsesOnOwnThread(UHttpClient client, string url, int count)
        {
            var references = new WeakReference[count];
            ExceptionDispatchInfo failure = null;
            var thread = new Thread(() =>
            {
                try
                {
                    for (int i = 0; i < references.Length; i++)
                        references[i] = DropStreamingResponse(client, url);
                }
                catch (Exception ex)
                {
                    failure = ExceptionDispatchInfo.Capture(ex); // unhandled, it would end the player
                }
            })
            { IsBackground = true };
            thread.Start();
            thread.Join(); // returns: every wait on that thread is bounded by AssertAsync
            failure?.Throw();
            return references;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference DropStreamingResponse(UHttpClient client, string url)
        {
            return new WeakReference(AssertAsync.Wait(client.SendStreamingAsync(new UHttpRequest(HttpMethod.GET, new Uri(url)))));
        }

        /// <summary>
        /// Collects until every dropped response is finalized, for at most <see cref="MaxCollectionRounds"/>
        /// rounds, and returns how many are.
        /// </summary>
        private static async Task<int> CollectAsync(WeakReference[] dropped)
        {
            int finalized = 0;
            for (int round = 0; round < MaxCollectionRounds && finalized < dropped.Length; round++)
            {
                // Lets this thread's stack unwind, so a stale reference in it does not survive every round.
                await Task.Yield();
                GC.Collect();
                GC.WaitForPendingFinalizers();
                finalized = CountFinalized(dropped);
            }

            return finalized;
        }

        // Not inlined: IsAlive may leave the target's address in this frame, which the next round must not scan.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int CountFinalized(WeakReference[] dropped)
        {
            int finalized = 0;
            foreach (var reference in dropped)
            {
                if (!reference.IsAlive)
                    finalized++;
            }

            return finalized;
        }

        /// <summary>
        /// Every connection gets a response head with a long Content-Length and a few body bytes, then
        /// stays open: the body never completes.
        /// </summary>
        private sealed class HoldingServer : IDisposable
        {
            private readonly TcpListener _listener;
            private readonly CancellationTokenSource _cts = new CancellationTokenSource();
            private readonly List<TcpClient> _clients = new List<TcpClient>();
            private readonly object _lock = new object();

            public HoldingServer()
            {
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                _ = Task.Run(AcceptLoop);
            }

            public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

            private async Task AcceptLoop()
            {
                while (!_cts.IsCancellationRequested)
                {
                    TcpClient client;
                    try
                    {
                        client = await _listener.AcceptTcpClientAsync();
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch (SocketException)
                    {
                        if (_cts.IsCancellationRequested)
                            break;
                        continue;
                    }

                    lock (_lock)
                        _clients.Add(client);

                    _ = Task.Run(() => ServeAsync(client));
                }
            }

            private async Task ServeAsync(TcpClient client)
            {
                try
                {
                    var stream = client.GetStream();
                    if (!await ReadRequestHeadersAsync(stream))
                        return;

                    var bytes = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 1000000\r\n\r\npartial");
                    await stream.WriteAsync(bytes, 0, bytes.Length);
                    await stream.FlushAsync(); // Dispose closes the socket
                }
                catch (Exception)
                {
                    // The client closed the connection, or the server is being disposed.
                }
            }

            private static async Task<bool> ReadRequestHeadersAsync(NetworkStream stream)
            {
                var buffer = new byte[1];
                int matched = 0; // matches \r\n\r\n
                while (matched < 4)
                {
                    int read = await stream.ReadAsync(buffer, 0, 1);
                    if (read == 0)
                        return false;
                    byte b = buffer[0];
                    matched = (matched % 2 == 0 && b == '\r') || (matched % 2 == 1 && b == '\n')
                        ? matched + 1
                        : (b == '\r' ? 1 : 0);
                }

                return true;
            }

            public void Dispose()
            {
                _cts.Cancel();
                _listener.Stop();
                lock (_lock)
                {
                    foreach (var client in _clients)
                    {
                        try { client.Close(); } catch { }
                    }

                    _clients.Clear();
                }
            }
        }
    }
}
