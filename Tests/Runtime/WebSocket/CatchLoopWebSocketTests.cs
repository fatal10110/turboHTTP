using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// The WebSocket loops with a catch (#1324): extensions are reset and disposed, and diagnostics raised, once each
    /// and in order, whichever of them throw.
    /// </summary>
    [TestFixture]
    public sealed class CatchLoopWebSocketTests
    {
        private static readonly Uri TestUri = new Uri("ws://localhost/catch-loop");

        // Guard only: what it waits for happens long before this, unless the loop under test stopped early.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

        // ResetExtensions catches in its body; DisposeExtensions calls a catching helper, like UHttpClient.
        [Test]
        public void ResetAndDisposeExtensions([Values("..", ".X", "X.", "...", ".X.", "XX.", "XXX")] string items)
        {
            var trace = new CatchLoopTrace(items);
            var extensions = CreateExtensions(trace);
            // The last holder of the connection's resources runs the loops: Dispose itself or the ending receive loop.
            var lastDisposed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            extensions[0].OnDisposed = () => lastDisposed.TrySetResult(true);

            AssertAsync.Run(async () =>
            {
                using var peer = CreatePeer(Names(trace, _ => true));
                var connection = await ConnectAsync(peer, extensions).ConfigureAwait(false);
                trace.Run(connection.Dispose);
                await Task.WhenAny(lastDisposed.Task, Task.Delay(Guard)).ConfigureAwait(false);
            });

            // Every extension is reset before the first one is disposed.
            trace.AssertVisited(
                "reset " + trace.LastToFirst.Replace(" ", " reset ") +
                " dispose " + trace.LastToFirst.Replace(" ", " dispose "));
        }

        // The server selects only the last extension: the handshake disposes the others through the catching helper.
        [Test]
        public void DisposeUnselectedExtensions([Values("...", ".X.", "X..", "XX.")] string items)
        {
            var trace = new CatchLoopTrace(items);
            var extensions = CreateExtensions(trace);
            int selected = trace.Count - 1;

            AssertAsync.Run(async () =>
            {
                using var peer = CreatePeer(Names(trace, i => i == selected));
                using var connection = await ConnectAsync(peer, extensions).ConfigureAwait(false);
                trace.AssertVisited("dispose 0 dispose 1");
            });
        }

        // Each raise posts the next snapshot, so one worker raises all of them in one Drain.
        [Test]
        public void DrainDiagnostics([Values("....", ".X", "X...", ".X..", "XX.X", "XXXX")] string items)
        {
            var trace = new CatchLoopTrace(items);
            WebSocketDiagnosticsDispatcher dispatcher = null;
            dispatcher = new WebSocketDiagnosticsDispatcher(
                metrics =>
                {
                    int index = (int)metrics.MessagesSent;
                    if (index + 1 < trace.Count)
                        dispatcher.PostMetrics(Snapshot(index + 1));
                    trace.Visit(index);
                },
                _ => { });

            dispatcher.PostMetrics(Snapshot(0));
            var worker = dispatcher.WorkerTask;
            trace.Run(() => AssertAsync.Run(() => worker, TimeSpan.FromSeconds(30)));

            trace.AssertVisited(trace.FirstToLast);
            Assert.AreSame(worker, dispatcher.WorkerTask, "one worker raised every snapshot");
        }

        // The catch of this loop leaves it: the entries before the malformed one are accepted once, none after it.
        [TestCase("x-item-0, x-item-1, x-item-2", true, "0 1 2")]
        [TestCase("x-item-0, x-item-1, =, x-item-2", false, "0 1")]
        [TestCase("=, x-item-0", false, "")]
        public void ProcessNegotiation(string header, bool success, string accepted)
        {
            var trace = new CatchLoopTrace("...");
            var extensions = CreateExtensions(trace);
            foreach (var extension in extensions)
                extension.RecordsNegotiation = true;
            var negotiator = new WebSocketExtensionNegotiator(extensions);

            WebSocketExtensionNegotiationResult result = null;
            trace.Run(() => result = negotiator.ProcessNegotiation(header));

            trace.AssertVisited(accepted);
            Assert.AreEqual(success, result.IsSuccess);
        }

        private static string Names(CatchLoopTrace trace, Func<int, bool> selected)
        {
            return string.Join(", ", Enumerable.Range(0, trace.Count).Where(selected).Select(i => "x-item-" + i));
        }

        private static TracedExtension[] CreateExtensions(CatchLoopTrace trace)
        {
            var extensions = new TracedExtension[trace.Count];
            for (int i = 0; i < extensions.Length; i++)
                extensions[i] = new TracedExtension(trace, i);
            return extensions;
        }

        private static InMemoryWebSocketPeer CreatePeer(string extensionsHeader)
        {
            return new InMemoryWebSocketPeer { HandshakeExtensionsHeader = extensionsHeader, AllowedRsvMask = 0x70 };
        }

        private static async Task<WebSocketConnection> ConnectAsync(InMemoryWebSocketPeer peer, TracedExtension[] extensions)
        {
            var options = WebSocketCloseSemanticsTests.CreateOptions();
            var factories = new List<Func<IWebSocketExtension>>();
            foreach (var extension in extensions)
                factories.Add(() => extension);
            options.ExtensionFactories = factories;

            var connection = new WebSocketConnection();
            try
            {
                await connection.ConnectAsync(TestUri, peer, options, CancellationToken.None).ConfigureAwait(false);
                return connection;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        private static WebSocketMetrics Snapshot(long messagesSent)
        {
            return new WebSocketMetrics(
                bytesSent: 0,
                bytesReceived: 0,
                messagesSent: messagesSent,
                messagesReceived: 0,
                framesSent: 0,
                framesReceived: 0,
                pingsSent: 0,
                pongsReceived: 0,
                uncompressedBytesSent: 0,
                compressedBytesSent: 0,
                compressedBytesReceived: 0,
                connectionUptime: TimeSpan.FromTicks(1),
                lastActivityAge: TimeSpan.Zero);
        }

        /// <summary>A throwing one throws from <see cref="Reset"/> and from <see cref="Dispose"/>.</summary>
        private sealed class TracedExtension : IWebSocketExtension
        {
            private readonly CatchLoopTrace _trace;
            private readonly int _index;

            public TracedExtension(CatchLoopTrace trace, int index)
            {
                _trace = trace;
                _index = index;
            }

            public string Name => "x-item-" + _index;

            public byte RsvBitMask => (byte)(0x10 << _index);

            public bool RecordsNegotiation { get; set; }

            public Action OnDisposed { get; set; }

            public IReadOnlyList<WebSocketExtensionOffer> BuildOffers() => new[] { new WebSocketExtensionOffer(Name) };

            public bool AcceptNegotiation(WebSocketExtensionParameters serverParams)
            {
                if (RecordsNegotiation)
                    _trace.Visit(_index);
                return true;
            }

            public IMemoryOwner<byte> TransformOutbound(ReadOnlyMemory<byte> payload, WebSocketOpcode opcode, out byte rsvBits)
            {
                rsvBits = 0;
                return null;
            }

            public IMemoryOwner<byte> TransformInbound(ReadOnlyMemory<byte> payload, WebSocketOpcode opcode, byte rsvBits) => null;

            public void Reset()
            {
                _trace.Record("reset");
                _trace.Visit(_index);
            }

            public void Dispose()
            {
                _trace.Record("dispose");
                try
                {
                    _trace.Visit(_index);
                }
                finally
                {
                    OnDisposed?.Invoke();
                }
            }
        }
    }
}
