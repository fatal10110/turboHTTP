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
    /// its own wait; a lookup every dial abandoned stays the host's one in-flight lookup until the resolver
    /// completes, so a hanging resolver holds at most one per host; the timeout's delay is cancelled when the
    /// lookup completes first. The resolver and the timeout delay are test seams driven by hand.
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
                using var pool = new TcpConnectionPool(TlsBackend.Auto, TimeSpan.FromSeconds(30), resolver.Resolve);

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
                using var pool = new TcpConnectionPool(TlsBackend.Auto, TimeSpan.FromSeconds(30), resolver.Resolve);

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
                using var pool = new TcpConnectionPool(TlsBackend.Auto, TimeSpan.FromSeconds(30), resolver.Resolve);
                using var cancelled = new CancellationTokenSource();

                var first = pool.ResolveDnsAsync("dns.test", cancelled.Token);
                var second = pool.ResolveDnsAsync("dns.test", CancellationToken.None);
                cancelled.Cancel();

                AssertAsync.ThrowsAsync<OperationCanceledException>(async () => await first);
                Assert.IsFalse(second.IsCompleted, "One dial's cancellation ended another dial's lookup.");

                resolver.Complete(0, Loopback);
                Assert.AreSame(Loopback, await second);
                Assert.AreEqual(1, resolver.Calls);
            }, TimeSpan.FromSeconds(30));
        }

        [Test]
        public void TimedOutLookup_StaysTheHostsOnlyLookup_UntilTheResolverCompletes()
        {
            AssertAsync.Run(async () =>
            {
                var resolver = new ManualResolver();
                var delays = new ManualDelays();
                using var pool = new TcpConnectionPool(TlsBackend.Auto, TimeSpan.FromSeconds(30), resolver.Resolve)
                {
                    DnsTimeoutDelayHook = delays.Delay
                };

                // Three dials in a row time out on a resolver that never answers.
                for (int i = 0; i < 3; i++)
                {
                    var dial = pool.ResolveDnsAsync("hang.test", CancellationToken.None);
                    delays.Fire(i);
                    var error = AssertAsync.ThrowsAsync<UHttpException>(async () => await dial);
                    Assert.AreEqual(UHttpErrorType.Timeout, error.HttpError.Type);
                }

                // Before #855 every timed-out dial left one more abandoned lookup behind.
                Assert.AreEqual(1, resolver.Calls, "A timed-out dial left an abandoned lookup and started another.");

                var joined = pool.ResolveDnsAsync("hang.test", CancellationToken.None);
                resolver.Complete(0, Loopback);
                Assert.AreSame(Loopback, await joined);
                Assert.AreEqual(1, resolver.Calls);
            }, TimeSpan.FromSeconds(30));
        }

        [Test]
        public void LookupCompletingFirst_CancelsTheTimeoutDelay()
        {
            AssertAsync.Run(async () =>
            {
                var resolver = new ManualResolver();
                var delays = new ManualDelays();
                using var pool = new TcpConnectionPool(TlsBackend.Auto, TimeSpan.FromSeconds(30), resolver.Resolve)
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
