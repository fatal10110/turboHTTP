using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.Logging;
using TurboHTTP.Tools.TlsInterop;

namespace TurboHTTP.Tools.H2Interop
{
    /// <summary>
    /// Kestrel (ASP.NET Core 8) as an in-process TLS server on loopback: HTTP/2 only for the interop rows; HTTP/2 and
    /// HTTP/1.1 for <c>serve</c> (#885), so a client that falls back to HTTP/1.1 is still served and only the Unity rows'
    /// protocol assertion catches it. The bidirectional soak (#1343) starts it with small socket buffers and no
    /// minimum data rates.
    /// </summary>
    internal sealed class KestrelHost : IAsyncDisposable
    {
        /// <summary>Read size of <c>POST /echo</c>: each chunk is written back and flushed before the next read.</summary>
        public const int EchoChunkBytes = 16 * 1024;

        private readonly WebApplication _app;
        private readonly SocketBufferProbe _probe;

        private KestrelHost(WebApplication app, int port, SocketBufferProbe probe)
        {
            _app = app;
            Port = port;
            _probe = probe;
        }

        public int Port { get; }

        /// <summary>Accepted connections seen by the socket-buffer hook (0 without <c>socketBufferBytes</c>).</summary>
        public int AcceptedConnections => Volatile.Read(ref _probe.Accepted);

        /// <summary>Largest effective SO_SNDBUF / SO_RCVBUF read back from an accepted socket (Linux doubles the request).</summary>
        public (int Send, int Receive) MaxEffectiveSocketBuffers =>
            (Volatile.Read(ref _probe.MaxSend), Volatile.Read(ref _probe.MaxReceive));

        /// <summary>
        /// Starts Kestrel on 127.0.0.1 with the per-run leaf certificate (HTTP/2 only unless <paramref name="allowHttp1"/>).
        /// </summary>
        /// <param name="socketBufferBytes">
        /// When positive: SO_SNDBUF and SO_RCVBUF of the listening socket (before listen, so the SYN-ACK window and
        /// accepted sockets inherit it) and of every accepted socket, read back per connection.
        /// </param>
        /// <param name="noDataRateLimits">
        /// Turns off Kestrel's minimum request/response data rates, so a client that stops reading or sending is
        /// caught by the client's own timers, not by the server tearing the connection down first.
        /// </param>
        /// <param name="connectionLog">When set: gets each connection's lines (<see cref="ConnectionLog"/>, #1914).</param>
        public static async Task<KestrelHost> StartAsync(
            string dir, int port = 0, bool allowHttp1 = false, int socketBufferBytes = 0, bool noDataRateLimits = false,
            Action<string> connectionLog = null)
        {
            using var pem = X509Certificate2.CreateFromPemFile(TestPki.Leaf(dir, "valid"), Path.Combine(dir, TestPki.KeyFile));
            var certificate = new X509Certificate2(pem.Export(X509ContentType.Pkcs12));
            var probe = new SocketBufferProbe();
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            if (socketBufferBytes > 0)
            {
                builder.WebHost.UseSockets(sockets => sockets.CreateBoundListenSocket = endpoint =>
                {
                    var listener = SocketTransportOptions.CreateDefaultBoundListenSocket(endpoint);
                    listener.SendBufferSize = socketBufferBytes;
                    listener.ReceiveBufferSize = socketBufferBytes;
                    return listener;
                });
            }

            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                kestrel.Limits.Http2.MaxStreamsPerConnection = 100;
                if (noDataRateLimits)
                {
                    kestrel.Limits.MinRequestBodyDataRate = null;
                    kestrel.Limits.MinResponseDataRate = null;
                }

                kestrel.Listen(IPAddress.Loopback, port, listen =>
                {
                    listen.Protocols = allowHttp1 ? HttpProtocols.Http1AndHttp2 : HttpProtocols.Http2;
                    if (socketBufferBytes > 0)
                    {
                        // Runs on the raw connection, before TLS: set the accepted socket's buffers again (Linux
                        // inherits them from the listener; this makes it explicit) and record what the kernel kept.
                        listen.Use(next => connection =>
                        {
                            var socket = connection.Features.Get<IConnectionSocketFeature>()?.Socket;
                            if (socket == null)
                                throw new InvalidOperationException("the soak needs Kestrel's socket transport (no IConnectionSocketFeature)");
                            socket.SendBufferSize = socketBufferBytes;
                            socket.ReceiveBufferSize = socketBufferBytes;
                            probe.Record(socket.SendBufferSize, socket.ReceiveBufferSize);
                            return next(connection);
                        });
                    }

                    if (connectionLog == null)
                        listen.UseHttps(certificate);
                    else
                        ConnectionLog.UseLoggedHttps(listen, certificate, connectionLog);
                });
            });

            var app = builder.Build();
            var www = Path.Combine(dir, InteropRows.WwwDir);
            var small = File.ReadAllBytes(Path.Combine(www, "small.txt"));
            var large = File.ReadAllBytes(Path.Combine(www, "large.bin"));
            app.MapGet("/small.txt", context => context.Response.Body.WriteAsync(small, 0, small.Length));
            app.MapGet("/large.bin", context => context.Response.Body.WriteAsync(large, 0, large.Length));
            app.MapPost("/upload", async context =>
            {
                using var body = new MemoryStream();
                await context.Request.Body.CopyToAsync(body).ConfigureAwait(false);
                await context.Response.Body.WriteAsync(body.GetBuffer(), 0, (int)body.Length).ConfigureAwait(false);
            });

            // Full-duplex echo (#1343): the response streams while the request body is still arriving, so the server
            // reads the upload only as fast as the client reads the download.
            app.MapPost("/echo", async context =>
            {
                var buffer = new byte[EchoChunkBytes];
                var input = context.Request.Body;
                var output = context.Response.Body;
                int read;
                while ((read = await input.ReadAsync(buffer, 0, buffer.Length, context.RequestAborted).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer, 0, read, context.RequestAborted).ConfigureAwait(false);
                    await output.FlushAsync(context.RequestAborted).ConfigureAwait(false);
                }
            });
            app.MapGet("/headers", context =>
            {
                for (int i = 0; i < InteropRows.ResponseHeaderCount; i++)
                    context.Response.Headers["x-h-" + i] = InteropRows.ResponseHeaderValue(i);
                return context.Response.WriteAsync("headers\n");
            });

            await app.StartAsync().ConfigureAwait(false);
            return new KestrelHost(app, new Uri(app.Urls.First()).Port, probe);
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync().ConfigureAwait(false);
            await _app.DisposeAsync().ConfigureAwait(false);
        }

        private sealed class SocketBufferProbe
        {
            public int Accepted;
            public int MaxSend;
            public int MaxReceive;

            public void Record(int send, int receive)
            {
                Interlocked.Increment(ref Accepted);
                Max(ref MaxSend, send);
                Max(ref MaxReceive, receive);
            }

            private static void Max(ref int field, int value)
            {
                int current;
                while (value > (current = Volatile.Read(ref field)) &&
                    Interlocked.CompareExchange(ref field, value, current) != current)
                {
                    // Lost the race to another connection: re-read and retry while the value is still larger.
                }
            }
        }
    }
}
