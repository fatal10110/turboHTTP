using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Transport.Connection
{
    /// <summary>
    /// The one dial path of the package (#854), used by <see cref="TcpConnectionPool"/> and the raw-socket
    /// WebSocket transport: resolve under a timeout, connect with Happy Eyeballs and the NAT64 fallback, wrap the
    /// socket in its base stream. It keeps no state. What differs between the callers is passed in: the lookup
    /// source, the NAT64 cache, the socket I/O mode and the exceptions a timeout becomes.
    /// </summary>
    internal static class ConnectionDialer
    {
        /// <summary>
        /// Resolves <paramref name="host"/> within <paramref name="timeoutMs"/>. Localhost names are loopback and
        /// never reach <paramref name="lookup"/> (RFC 6761 Section 6.3, #322). <paramref name="ct"/> and the
        /// timeout end only the wait, never the lookup; the timeout's timer is cancelled as soon as the wait ends
        /// (#855, #1092).
        /// </summary>
        /// <param name="host">The host name or IP literal to resolve.</param>
        /// <param name="timeoutMs">Longest wait for the lookup.</param>
        /// <param name="lookup">Starts the lookup, or joins one in flight.</param>
        /// <param name="timeoutError">Creates the caller's exception for a lookup that timed out.</param>
        /// <param name="ct">Caller cancellation; never reported as a timeout.</param>
        /// <param name="sharedLookupTimedOut">
        /// Null when each call of <paramref name="lookup"/> starts a lookup of its own: the fault of one this
        /// method stops waiting for is then observed here. A caller whose dials share lookups passes a callback
        /// that runs before <paramref name="timeoutError"/>, so it can drop the timed-out one, and observes the
        /// faults itself.
        /// </param>
        /// <param name="delay">
        /// Test seam: replaces <see cref="Task.Delay(int, CancellationToken)"/> of the timeout; null keeps it.
        /// </param>
        internal static async Task<IPAddress[]> ResolveAsync(
            string host,
            int timeoutMs,
            Func<string, Task<IPAddress[]>> lookup,
            Func<int, Exception> timeoutError,
            CancellationToken ct,
            Action<string, Task<IPAddress[]>> sharedLookupTimedOut = null,
            Func<int, CancellationToken, Task> delay = null)
        {
            if (LocalhostNames.IsLocalhostName(host))
                return LocalhostNames.GetLoopbackAddresses();

            // Dns.GetHostAddressesAsync has no CancellationToken in .NET Standard 2.1.
            // Wrap with a timeout to prevent 30+ second hangs on mobile networks.
            var dnsTask = lookup(host);

            Task completed;
            Task timeoutTask;
            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeoutTask = delay != null ? delay(timeoutMs, timeoutCts.Token) : Task.Delay(timeoutMs, timeoutCts.Token);
                try
                {
                    completed = await Task.WhenAny(dnsTask, timeoutTask).ConfigureAwait(false);
                }
                finally
                {
                    // Cancelling, not only disposing, stops the delay's timer.
                    timeoutCts.Cancel();
                }
            }

            if (completed != timeoutTask)
                return await dnsTask.ConfigureAwait(false);

            if (sharedLookupTimedOut == null)
            {
                _ = dnsTask.ContinueWith(
                    static t => { _ = t.Exception; },
                    CancellationToken.None,
                    TaskContinuationOptions.NotOnRanToCompletion,
                    TaskScheduler.Default);
            }

            // Cancellation first: it is not a DNS timeout, and it leaves a shared lookup to the other dials.
            ct.ThrowIfCancellationRequested();

            sharedLookupTimedOut?.Invoke(host, dnsTask);
            throw timeoutError(timeoutMs);
        }

        /// <summary>
        /// Connects to the first reachable address of <paramref name="addresses"/> (RFC 8305), each race under
        /// <paramref name="connectTimeout"/>. An IPv4 literal without an IPv4 route retries through
        /// NAT64-synthesized addresses (RFC 8305 Section 7.1, #167). The caller owns the returned socket.
        /// </summary>
        /// <param name="host">The dialed host; decides whether the NAT64 fallback applies.</param>
        /// <param name="addresses">The addresses <paramref name="host"/> resolved to.</param>
        /// <param name="port">Remote port.</param>
        /// <param name="connectTimeout">Deadline of one Happy Eyeballs race.</param>
        /// <param name="happyEyeballsOptions">Racing options.</param>
        /// <param name="resolve">Resolves the NAT64 discovery name, with the caller's DNS timeout and errors.</param>
        /// <param name="timeoutError">
        /// Creates the caller's exception for an expired <paramref name="connectTimeout"/>; null keeps the
        /// <see cref="TimeoutException"/>.
        /// </param>
        /// <param name="ct">Caller cancellation; surfaces as <see cref="OperationCanceledException"/>.</param>
        /// <param name="nat64Cache">What earlier dials learned about the network's NAT64 (#818); null for none.</param>
        /// <param name="connector">Test seam: replaces the TCP connect to one address; null keeps it.</param>
        /// <remarks>A race in which every address failed rethrows the first failure with its stack trace.</remarks>
        internal static Task<Socket> ConnectAsync(
            string host,
            IPAddress[] addresses,
            int port,
            TimeSpan connectTimeout,
            HappyEyeballsOptions happyEyeballsOptions,
            Func<string, Task<IPAddress[]>> resolve,
            Func<TimeSpan, TimeoutException, Exception> timeoutError,
            CancellationToken ct,
            Nat64PrefixCache nat64Cache = null,
            Func<IPAddress, int, CancellationToken, Task<Socket>> connector = null)
        {
            return Nat64AddressSynthesizer.ConnectWithLiteralFallbackAsync(
                host,
                addresses,
                candidates => RaceAsync(
                    candidates, port, connectTimeout, happyEyeballsOptions, timeoutError, ct, connector),
                resolve,
                ct,
                nat64Cache);
        }

        /// <summary>
        /// The stream <paramref name="mode"/> reads and writes <paramref name="socket"/> through. It owns the
        /// socket and closes it when disposed (the hold of <see cref="HoldingNetworkStream"/>, or channel
        /// ownership). <see cref="HoldingNetworkStream"/> releases the handle only once a read pending at disposal
        /// ended (#384). With <paramref name="disposeWaits"/> false the dispose of a channel mode never blocks, so a
        /// token callback may run it (<see cref="SocketChannelStream"/>); <see cref="HoldingNetworkStream"/> never does.
        /// </summary>
        internal static Stream CreateBaseStream(Socket socket, SocketIoMode mode, bool disposeWaits = true)
        {
            switch (mode)
            {
                case SocketIoMode.Saea:
                    return new SocketChannelStream(new SaeaSocketChannel(socket), disposeWaits);
                case SocketIoMode.PollSelect:
                    return new SocketChannelStream(new PollSelectSocketChannel(socket), disposeWaits);
                default: // NetworkStream
                    return new HoldingNetworkStream(socket);
            }
        }

        private static async Task<Socket> RaceAsync(
            IPAddress[] addresses,
            int port,
            TimeSpan connectTimeout,
            HappyEyeballsOptions happyEyeballsOptions,
            Func<TimeSpan, TimeoutException, Exception> timeoutError,
            CancellationToken ct,
            Func<IPAddress, int, CancellationToken, Task<Socket>> connector)
        {
            try
            {
                return await HappyEyeballsConnector.ConnectAsync(
                    addresses,
                    port,
                    connectTimeout,
                    happyEyeballsOptions,
                    ct,
                    connector).ConfigureAwait(false);
            }
            catch (Exception ex) when (
                (ex is TimeoutException && timeoutError != null && !ct.IsCancellationRequested) ||
                (ex is AggregateException wrapped && wrapped.InnerExceptions.Count > 0))
            {
                // One clause: under IL2CPP an exception thrown by an earlier clause of a filtered try is
                // caught by a later one (#320).
                if (ex is AggregateException aggregate)
                {
                    ExceptionDispatchInfo.Capture(aggregate.InnerExceptions[0]).Throw();
                    throw;
                }

                throw timeoutError(connectTimeout, (TimeoutException)ex);
            }
        }
    }
}
