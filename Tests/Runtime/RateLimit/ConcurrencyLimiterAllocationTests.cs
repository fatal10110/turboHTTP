#if NETCOREAPP
using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.RateLimit;

namespace TurboHTTP.Tests.RateLimit
{
    /// <summary>
    /// An acquire that finds both permits free creates no <see cref="CancellationTokenSource"/> (#507): what it
    /// allocates is accounted for to the byte, and a linked source would show on top.
    /// </summary>
    [TestFixture]
    public sealed class ConcurrencyLimiterAllocationTests
    {
        private const string Host = "a.test";

        [Test]
        public void UncontendedAcquire_AllocatesNoCancellationTokenSource()
        {
            using var limiter = new ConcurrencyLimiter(maxConnectionsPerHost: 1, maxTotalConnections: 1);
            using var caller = new CancellationTokenSource();

#pragma warning disable CS0618 // The obsolete AcquireAsync/Release(string) pair is measured until it is removed (#1492).
            var acquire = ThreadAllocations.PerRun(() =>
            {
                var pending = limiter.AcquireAsync(Host, caller.Token);
                if (!pending.IsCompletedSuccessfully)
                    throw new AssertionException("The acquire waited: " + pending.Exception);
                limiter.Release(Host);
            });
            var stateMachines = StateMachineBytes(nameof(ConcurrencyLimiter.AcquireAsync), typeof(CancellationToken)) +
                CoreStateMachineBytes();
#pragma warning restore CS0618

            Report("limiter_uncontended_acquire", acquire, stateMachines);
            Assert.AreEqual(stateMachines, acquire);
        }

        // The acquire ConcurrencyInterceptor makes for every request.
        [Test]
        public void UncontendedRequestLease_AllocatesOnlyTheLease()
        {
            using var limiter = new ConcurrencyLimiter(1, 1, maxQueueLength: 1, maxWait: TimeSpan.FromSeconds(30));
            using var caller = new CancellationTokenSource();

            var acquire = ThreadAllocations.PerRun(() =>
            {
                var pending = limiter.AcquireLeaseAsync(Host, TimeSpan.FromSeconds(10), caller.Token);
                if (!pending.IsCompletedSuccessfully)
                    throw new AssertionException("The acquire waited.");
                pending.Result.Dispose();
            });
            var lease = ObjectBytes(typeof(ConcurrencyLimiter.Lease));
            var stateMachines = CoreStateMachineBytes() + StateMachineBytes(
                nameof(ConcurrencyLimiter.AcquireLeaseAsync), typeof(TimeSpan), typeof(CancellationToken));

            Report("limiter_uncontended_lease", acquire, stateMachines);
            Assert.AreEqual(lease + stateMachines, acquire);
        }

        private static void Report(string name, long bytes, long stateMachines)
        {
            // What the wait path adds: a source linked to the caller's token and the limiter's dispose token.
            using var caller = new CancellationTokenSource();
            using var dispose = new CancellationTokenSource();
            var linkedSource = ThreadAllocations.PerRun(
                () => CancellationTokenSource.CreateLinkedTokenSource(caller.Token, dispose.Token).Dispose());

            TestContext.Out.WriteLine(
                name + " managed_bytes=" + bytes + " debug_state_machine_bytes=" + stateMachines +
                " linked_source_bytes=" + linkedSource);
            Assert.Greater(linkedSource, 0, "a linked source must be visible to the meter");
        }

        private static long CoreStateMachineBytes()
        {
            return StateMachineBytes("AcquireCoreAsync", typeof(TimeSpan), typeof(CancellationToken));
        }

        // An unoptimized build compiles an async state machine as a class, a release build as a struct.
        private static long StateMachineBytes(string method, params Type[] parametersAfterHost)
        {
            var parameters = new Type[parametersAfterHost.Length + 1];
            parameters[0] = typeof(string);
            parametersAfterHost.CopyTo(parameters, 1);

            var type = typeof(ConcurrencyLimiter)
                .GetMethod(method, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, parameters, null)
                .GetCustomAttribute<AsyncStateMachineAttribute>()
                .StateMachineType;
            return type.IsValueType ? 0 : ObjectBytes(type);
        }

        // One instance without running its constructor, so nothing a constructor allocates is counted.
        private static long ObjectBytes(Type type)
        {
            return ThreadAllocations.PerRun(() => GC.KeepAlive(RuntimeHelpers.GetUninitializedObject(type)));
        }
    }
}
#endif
