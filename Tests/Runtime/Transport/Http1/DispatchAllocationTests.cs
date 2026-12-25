#if NETCOREAPP
using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Proxy;
using TurboHTTP.Transport.Tcp;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// What the dispatch layer allocates for a GET on a reused connection (#823), exact on .NET: whole transport
    /// dispatches over an in-memory connection that completes synchronously, so everything runs on the measured
    /// thread. The harness runs a DEBUG build; only differences between two requests are asserted, the totals are
    /// printed.
    /// </summary>
    [TestFixture]
    public sealed class DispatchAllocationTests
    {
        private const string ShortHost = "example.com";
        private const int ProxyPort = 3128;
        private static readonly TimeSpan NeverFires = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromMinutes(20);
        // One valid label longer than ShortHost: a key string built for it is over a hundred bytes larger.
        private static readonly string LongHost = new string('a', 60) + "." + ShortHost;

        [Test]
        public void ReusedConnectionGet_LongerHost_AddsNoAllocation()
        {
            long baseline = DirectBytes(ShortHost, NeverFires);
            long longHost = DirectBytes(LongHost, NeverFires);

            TestContext.WriteLine("[#823][Allocation] reused direct request=" + baseline + " longer host=" + longHost);
            Assert.AreEqual(0, longHost - baseline, "bytes a longer host adds: the pool key is built per request");
        }

        [Test]
        public void ForwardedGet_LongerProxyHost_AddsNoAllocation()
        {
            long baseline = ForwardedBytes(ShortHost);
            long longHost = ForwardedBytes(LongHost);

            TestContext.WriteLine("[#823][Allocation] reused forwarded request=" + baseline + " longer proxy host=" + longHost);
            Assert.AreEqual(0, longHost - baseline, "bytes a longer proxy host adds: a proxy key is built per request");
        }

        // The bound borrows the source and the timer of the request (#823), so it adds only the two async methods
        // that run when it is armed; their state machines are objects in this unoptimized build.
        [Test]
        public void ReusedConnectionGet_FirstByteBound_AddsNoTokenSourceOrTimer()
        {
            long unbounded = DirectBytes(ShortHost, Timeout.InfiniteTimeSpan);
            long bounded = DirectBytes(ShortHost, NeverFires);
            long stateMachines = StateMachineBytes(typeof(Http11Exchange), "AwaitFirstResponseByteAsync") +
                StateMachineBytes(typeof(BufferedStreamReader), nameof(BufferedStreamReader.EnsureBufferedAsync));

            TestContext.WriteLine("[#823][Allocation] reused direct request, no first-byte bound=" + unbounded +
                " bound=" + bounded + " state machines=" + stateMachines);
            Assert.AreEqual(0, bounded - unbounded - stateMachines, "bytes the first-byte bound adds");
        }

        private static long DirectBytes(string host, TimeSpan firstByteBound)
        {
            using var pair = ProxiedRequestAllocationTests.SocketPair.Create();
            using var pool = new TcpConnectionPool(
                maxConnectionsPerHost: 1, tlsBackend: TlsBackend.SslStream, reusedConnectionFirstByteTimeout: firstByteBound);
            using var transport = new RawSocketTransport(pool, TlsBackend.SslStream);
            var connection = new PooledConnection(
                pair.Client, new ProxiedRequestAllocationTests.RepeatingResponseStream(), host, 80, false);
            Seed(pool, connection.PoolKey, connection);
            using var request = Get("http://" + host + "/path");
            return ThreadAllocations.PerRun(() => Send(transport, request));
        }

        private static long ForwardedBytes(string proxyHost)
        {
            var stream = new ProxiedRequestAllocationTests.RepeatingResponseStream();
            using var pair = ProxiedRequestAllocationTests.SocketPair.Create();
            using var pool = new TcpConnectionPool(maxConnectionsPerHost: 1, tlsBackend: TlsBackend.SslStream);
            using var transport = new RawSocketTransport(pool, TlsBackend.SslStream);
            var key = ProxyConnector.BuildForwardProxyPoolKey(proxyHost, ProxyPort);
            var connection = new PooledConnection(pair.Client, stream, proxyHost, ProxyPort, false);
            connection.UpdateTransportBinding(stream, proxyHost, ProxyPort, false, key, null, null, null);
            Seed(pool, key, connection);
            var proxy = new ProxySettings { Address = new Uri("http://" + proxyHost + ":" + ProxyPort) };
            using var request = Get("http://origin.test/path").WithMetadata(RequestMetadataKeys.ProxySettings, proxy);
            return ThreadAllocations.PerRun(() => Send(transport, request));
        }

        private static UHttpRequest Get(string url) =>
            new UHttpRequest(HttpMethod.GET, new Uri(url))
                .WithTimeout(RequestTimeout)
                .WithMetadata(RequestMetadataKeys.AllowCleartext, true);

        private static void Send(RawSocketTransport transport, UHttpRequest request)
        {
            var dispatch = TransportDispatchHelper.CollectResponseAsync(
                transport.DispatchAsync, request, new RequestContext(request), CancellationToken.None);
            // Not an Assert: a constraint allocates.
            if (dispatch.Status != TaskStatus.RanToCompletion)
                throw new InvalidOperationException("The dispatch must complete synchronously.", dispatch.Exception);
            dispatch.Result.Dispose();
        }

        private static void Seed(TcpConnectionPool pool, string key, PooledConnection connection)
        {
            var idle = (ConcurrentDictionary<string, IdleConnectionStack>)typeof(TcpConnectionPool)
                .GetField("_idleConnections", BindingFlags.NonPublic | BindingFlags.Instance)
                .GetValue(pool);
            idle.GetOrAdd(key, _ => new IdleConnectionStack()).Push(connection);
        }

        // An async method's state machine is an object only in code compiled without optimization (this harness).
        private static long StateMachineBytes(Type owner, string method)
        {
            var type = owner
                .GetMethod(method, BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .GetCustomAttribute<AsyncStateMachineAttribute>()
                .StateMachineType;
            return type.IsValueType ? 0 : ThreadAllocations.PerRun(() => RuntimeHelpers.GetUninitializedObject(type));
        }
    }
}
#endif
