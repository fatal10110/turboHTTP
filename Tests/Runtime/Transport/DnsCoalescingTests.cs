using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// #855: concurrent dials to one host share one in-flight DNS lookup; a dial's token or timeout ends only
    /// its own wait; a timed-out lookup is unmapped so the next dial starts a fresh one, while dials that
    /// joined it before the timeout still get its answer (one abandoned lookup per host per timeout window);
    /// the timeout's delay is cancelled when the lookup completes first. The resolver and the timeout delay are test seams driven by hand.
    /// </summary>
    [TestFixture]
    public sealed class DnsCoalescingTests
    {
        private static readonly IPAddress[] Loopback = { IPAddress.Loopback };

        [Test]
        public void ConcurrentLookupsOfOneHost_ShareOneResolverCall()
        {
            AssertAsync.Run(async () =>
            {
                var resolver = new ManualResolver();
                using var pool = new TcpConnectionPool(
                    new TcpConnectionPoolSeams(dnsResolver: resolver.Resolve), dnsTimeout: TimeSpan.FromSeconds(30));

                var first = pool.ResolveDnsAsync("dns.test", CancellationToken.None);
                var second = pool.ResolveDnsAsync("DNS.test", CancellationToken.None);
                Assert.AreEqual(1, resolver.Calls, "The second dial started its own lookup.");

                resolver.Complete(0, Loopback);
                Assert.AreSame(Loopback, await first);
                Assert.AreSame(Loopback, await second);

                // A completed lookup is not a cache: the next dial asks the resolver again.
                var third = pool.ResolveDnsAsync("dns.test", CancellationToken.None);
                Assert.AreEqual(2, resolver.Calls);
                resolver.Complete(1, Loopback);
                Assert.AreSame(Loopback, await third);
            }, TimeSpan.FromSeconds(30));
        }

        [Test]
        public void FailedSharedLookup_FailsEveryWaitingDial()
        {
            AssertAsync.Run(async () =>
            {
                var resolver = new ManualResolver();
                using var pool = new TcpConnectionPool(
                    new TcpConnectionPoolSeams(dnsResolver: resolver.Resolve), dnsTimeout: TimeSpan.FromSeconds(30));

                var first = pool.ResolveDnsAsync("dns.test", CancellationToken.None);
                var second = pool.ResolveDnsAsync("dns.test", CancellationToken.None);
                resolver.Fail(0, new SocketException((int)SocketError.HostNotFound));

                AssertAsync.ThrowsAsync<SocketException>(async () => await first);
                AssertAsync.ThrowsAsync<SocketException>(async () => await second);
                Assert.AreEqual(1, resolver.Calls);
            }, TimeSpan.FromSeconds(30));
        }

        [Test]
        public void CancelledDial_DoesNotCancelTheSharedLookup()
        {
            AssertAsync.Run(async () =>
            {
                var resolver = new ManualResolver();
                using var pool = new TcpConnectionPool(
                    new TcpConnectionPoolSeams(dnsResolver: resolver.Resolve), dnsTimeout: TimeSpan.FromSeconds(30));
                using var cancelled = new CancellationTokenSource();

                var first = pool.ResolveDnsAsync("dns.test", cancelled.Token);
                var second = pool.ResolveDnsAsync("dns.test", CancellationToken.None);
                cancelled.Cancel();

                AssertAsync.ThrowsInstanceOfAsync<OperationCanceledException>(async () => await first);
                Assert.IsFalse(second.IsCompleted, "One dial's cancellation ended another dial's lookup.");

                resolver.Complete(0, Loopback);
                Assert.AreSame(Loopback, await second);
                Assert.AreEqual(1, resolver.Calls);
            }, TimeSpan.FromSeconds(30));
        }

        [Test]
        public void TimedOutLookup_IsUnmapped_SoTheNextDialStartsAFreshLookup()
        {
            AssertAsync.Run(async () =>
            {
                var resolver = new ManualResolver();
                var delays = new ManualDelays();
                using var pool = new TcpConnectionPool(
                    new TcpConnectionPoolSeams(dnsResolver: resolver.Resolve), dnsTimeout: TimeSpan.FromSeconds(30))
                {
                    DnsTimeoutDelayHook = delays.Delay
                };

                // Two concurrent dials share one lookup (before #855 each started its own).
                var first = pool.ResolveDnsAsync("hang.test", CancellationToken.None);
                var second = pool.ResolveDnsAsync("hang.test", CancellationToken.None);
                Assert.AreEqual(1, resolver.Calls, "Concurrent dials started one lookup each.");

                // The first dial times out: only its wait ends, the second keeps the shared lookup.
                delays.Fire(0);
                var error = AssertAsync.ThrowsAsync<UHttpException>(async () => await first);
                Assert.AreEqual(UHttpErrorType.Timeout, error.HttpError.Type);
                Assert.IsFalse(second.IsCompleted, "One dial's timeout ended another dial's wait.");

                // The timed-out lookup is unmapped: the next dial asks the resolver again.
                var third = pool.ResolveDnsAsync("hang.test", CancellationToken.None);
                Assert.AreEqual(2, resolver.Calls, "A dial after a timeout joined the timed-out lookup.");

                // The late answer of the old lookup reaches the dial that joined it, and its completion does
                // not unmap the fresh lookup.
                resolver.Complete(0, Loopback);
                Assert.AreSame(Loopback, await second);
                var fourth = pool.ResolveDnsAsync("hang.test", CancellationToken.None);
                Assert.AreEqual(2, resolver.Calls, "The old lookup's completion unmapped the fresh lookup.");

                resolver.Complete(1, Loopback);
                Assert.AreSame(Loopback, await third);
                Assert.AreSame(Loopback, await fourth);
            }, TimeSpan.FromSeconds(30));
        }

        [Test]
        public void LookupCompletingFirst_CancelsTheTimeoutDelay()
        {
            AssertAsync.Run(async () =>
            {
                var resolver = new ManualResolver();
                var delays = new ManualDelays();
                using var pool = new TcpConnectionPool(
                    new TcpConnectionPoolSeams(dnsResolver: resolver.Resolve), dnsTimeout: TimeSpan.FromSeconds(30))
                {
                    DnsTimeoutDelayHook = delays.Delay
                };

                var dial = pool.ResolveDnsAsync("dns.test", CancellationToken.None);
                Assert.AreEqual(1, delays.Count);
                Assert.IsFalse(delays.Token(0).IsCancellationRequested);

                resolver.Complete(0, Loopback);
                Assert.AreSame(Loopback, await dial);
                Assert.IsTrue(delays.Token(0).IsCancellationRequested, "The DNS timeout timer outlived the lookup.");
            }, TimeSpan.FromSeconds(30));
        }

        /// <summary>A resolver whose lookups the test completes by index.</summary>
        private sealed class ManualResolver
        {
            private readonly List<TaskCompletionSource<IPAddress[]>> _lookups = new List<TaskCompletionSource<IPAddress[]>>();
            private readonly object _lock = new object();

            public int Calls
            {
                get
                {
                    lock (_lock)
                        return _lookups.Count;
                }
            }

            public Task<IPAddress[]> Resolve(string host)
            {
                var lookup = new TaskCompletionSource<IPAddress[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_lock)
                    _lookups.Add(lookup);
                return lookup.Task;
            }

            public void Complete(int index, IPAddress[] addresses)
            {
                lock (_lock)
                    _lookups[index].TrySetResult(addresses);
            }

            public void Fail(int index, Exception error)
            {
                lock (_lock)
                    _lookups[index].TrySetException(error);
            }
        }

        /// <summary>DNS timeout delays the test fires by index; each ends early when its token is cancelled.</summary>
        private sealed class ManualDelays
        {
            private readonly List<TaskCompletionSource<bool>> _delays = new List<TaskCompletionSource<bool>>();
            private readonly List<CancellationToken> _tokens = new List<CancellationToken>();
            private readonly object _lock = new object();

            public int Count
            {
                get
                {
                    lock (_lock)
                        return _delays.Count;
                }
            }

            public CancellationToken Token(int index)
            {
                lock (_lock)
                    return _tokens[index];
            }

            public Task Delay(int milliseconds, CancellationToken token)
            {
                var delay = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                token.Register(() => delay.TrySetCanceled());
                lock (_lock)
                {
                    _delays.Add(delay);
                    _tokens.Add(token);
                }

                return delay.Task;
            }

            public void Fire(int index)
            {
                lock (_lock)
                    _delays[index].TrySetResult(true);
            }
        }
    }
}
