using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #1507: <see cref="UHttpClient.UnregisterPluginAsync"/> releases the plugin lifecycle gate before the
    /// plugin's <see cref="IHttpPlugin.ShutdownAsync"/> (so a plugin may register or unregister plugins from
    /// it without deadlocking), keeps the name reserved until the shutdown ends, and reports the caller's
    /// cancellation as <see cref="OperationCanceledException"/>, not as a shutdown timeout.
    /// </summary>
    [TestFixture]
    public class PluginUnregisterLifecycleTests
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

        [Test]
        public void Unregister_CallerCancelsDuringShutdown_ThrowsOperationCanceled()
        {
            AssertAsync.Run(async () =>
            {
                using var client = CreateClient(TimeSpan.FromMinutes(5));
                var plugin = new ShutdownPlugin("cancelled") { WaitForCancellation = true };
                await client.RegisterPluginAsync(plugin);
                using var cts = new CancellationTokenSource();

                var unregister = client.UnregisterPluginAsync("cancelled", cts.Token);
                await TestHelpers.AssertCompletesWithinAsync(plugin.ShutdownEntered.Task, Bound, "ShutdownAsync not entered");
                cts.Cancel();

                // Before #1507 the caller's cancellation surfaced as PluginException("shutdown", "timed out").
                await TestHelpers.AssertThrowsInstanceOfAsync<OperationCanceledException>(
                    () => TestHelpers.AssertCompletesWithinAsync(unregister, Bound, "unregistration did not end"));
                Assert.AreEqual(0, client.GetRegisteredPlugins().Count, "the plugin is removed either way");

                // The name is released once the cancelled shutdown ended.
                await client.RegisterPluginAsync(new ShutdownPlugin("cancelled"));
                Assert.AreEqual(1, client.GetRegisteredPlugins().Count);
            });
        }

        [Test]
        public void Unregister_ShutdownTimeout_IsStillPluginException()
        {
            AssertAsync.Run(async () =>
            {
                using var client = CreateClient(TimeSpan.FromMilliseconds(20));
                var plugin = new ShutdownPlugin("slow") { WaitForCancellation = true };
                await client.RegisterPluginAsync(plugin);

                var error = await TestHelpers.AssertThrowsAsync<PluginException>(
                    () => TestHelpers.AssertCompletesWithinAsync(client.UnregisterPluginAsync("slow"), Bound, "unregistration did not end"));

                StringAssert.Contains("timed out", error.Message);
                Assert.IsInstanceOf<OperationCanceledException>(error.InnerException);
            });
        }

        [Test]
        public void Unregister_PluginOwnCancellation_WithoutCallerCancellation_IsShutdownFailure()
        {
            AssertAsync.Run(async () =>
            {
                using var client = CreateClient(TimeSpan.FromMinutes(5));
                var plugin = new ShutdownPlugin("own-cancel") { ThrowOwnCancellation = true };
                await client.RegisterPluginAsync(plugin);

                var error = await TestHelpers.AssertThrowsAsync<PluginException>(
                    () => client.UnregisterPluginAsync("own-cancel"));

                StringAssert.Contains("failed during shutdown", error.Message);
                Assert.IsInstanceOf<OperationCanceledException>(error.InnerException);
            });
        }

        [Test]
        public void RegisterAndUnregisterOtherPlugins_FromOwnShutdown_IsSupported_AndDoesNotDeadlock()
        {
            AssertAsync.Run(async () =>
            {
                using var client = CreateClient(TimeSpan.FromMinutes(5));
                await client.RegisterPluginAsync(new ShutdownPlugin("old-dependency"));
                var replacement = new ShutdownPlugin("replacement");
                var composite = new ShutdownPlugin("composite")
                {
                    OnShutdown = async ct =>
                    {
                        await client.UnregisterPluginAsync("old-dependency", ct).ConfigureAwait(false);
                        await client.RegisterPluginAsync(replacement, ct).ConfigureAwait(false);
                    }
                };
                await client.RegisterPluginAsync(composite);

                // Before #1507 the gate was held across ShutdownAsync, so both nested calls waited for it forever.
                await TestHelpers.AssertCompletesWithinAsync(
                    client.UnregisterPluginAsync("composite"), Bound, "unregistration deadlocked on the lifecycle gate");

                var registered = client.GetRegisteredPlugins();
                Assert.AreEqual(1, registered.Count);
                Assert.AreEqual("replacement", registered[0].Name);
            });
        }

        [Test]
        public void RegisterOrUnregisterItself_FromOwnShutdown_FailsFast_AndDoesNotDeadlock()
        {
            AssertAsync.Run(async () =>
            {
                using var client = CreateClient(TimeSpan.FromMinutes(5));
                Exception registerError = null;
                Exception unregisterError = null;
                ShutdownPlugin self = null;
                self = new ShutdownPlugin("self")
                {
                    OnShutdown = async ct =>
                    {
                        registerError = await CaptureAsync(() => client.RegisterPluginAsync(self, ct)).ConfigureAwait(false);
                        unregisterError = await CaptureAsync(() => client.UnregisterPluginAsync("SELF", ct)).ConfigureAwait(false);
                    }
                };
                await client.RegisterPluginAsync(self);

                await TestHelpers.AssertCompletesWithinAsync(
                    client.UnregisterPluginAsync("self"), Bound, "unregistration deadlocked");

                Assert.IsInstanceOf<PluginException>(registerError, "re-registering a plugin that is shutting down fails fast");
                StringAssert.Contains("shutting down", registerError.Message);
                Assert.IsInstanceOf<PluginException>(unregisterError, "unregistering a plugin that is shutting down fails fast");
                StringAssert.Contains("shutting down", unregisterError.Message);
                Assert.AreEqual(1, self.ShutdownCount);
                Assert.AreEqual(0, client.GetRegisteredPlugins().Count);
            });
        }

        [Test]
        public void SameName_WhileShuttingDown_IsRejected_AndAcceptedAfterShutdownEnds()
        {
            AssertAsync.Run(async () =>
            {
                using var client = CreateClient(TimeSpan.FromMinutes(5));
                var plugin = new ShutdownPlugin("gated") { GateShutdown = true };
                await client.RegisterPluginAsync(plugin);

                var unregister = client.UnregisterPluginAsync("gated");
                await TestHelpers.AssertCompletesWithinAsync(plugin.ShutdownEntered.Task, Bound, "ShutdownAsync not entered");

                await TestHelpers.AssertThrowsAsync<PluginException>(
                    () => TestHelpers.AssertCompletesWithinAsync(client.RegisterPluginAsync(new ShutdownPlugin("GATED")), Bound, "register waited"));
                await TestHelpers.AssertThrowsAsync<PluginException>(
                    () => TestHelpers.AssertCompletesWithinAsync(client.UnregisterPluginAsync("gated"), Bound, "unregister waited"));

                // Another plugin registers while the shutdown runs: the gate is not held across it.
                await TestHelpers.AssertCompletesWithinAsync(
                    client.RegisterPluginAsync(new ShutdownPlugin("other")), Bound, "registration waited for another plugin's shutdown");

                plugin.ReleaseShutdown();
                await TestHelpers.AssertCompletesWithinAsync(unregister, Bound, "unregistration did not end");

                await client.RegisterPluginAsync(new ShutdownPlugin("gated"));
                Assert.AreEqual(2, client.GetRegisteredPlugins().Count);
            });
        }

        private static UHttpClient CreateClient(TimeSpan shutdownTimeout)
        {
            return new UHttpClient(new UHttpClientOptions
            {
                Transport = new MockTransport(),
                DisposeTransport = true,
                PluginShutdownTimeout = shutdownTimeout
            });
        }

        private static async Task<Exception> CaptureAsync(Func<Task> action)
        {
            try
            {
                await action().ConfigureAwait(false);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        private sealed class ShutdownPlugin : IHttpPlugin
        {
            private readonly TaskCompletionSource<bool> _releaseShutdown =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _shutdownCount;

            public ShutdownPlugin(string name)
            {
                Name = name;
            }

            public string Name { get; }
            public string Version => "1.0.0";
            public PluginCapabilities Capabilities => PluginCapabilities.None;
            public bool WaitForCancellation { get; set; }
            public bool ThrowOwnCancellation { get; set; }
            public bool GateShutdown { get; set; }
            public Func<CancellationToken, Task> OnShutdown { get; set; }
            public int ShutdownCount => Volatile.Read(ref _shutdownCount);

            public TaskCompletionSource<bool> ShutdownEntered { get; } =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public void ReleaseShutdown() => _releaseShutdown.TrySetResult(true);

            public ValueTask InitializeAsync(PluginContext context, CancellationToken cancellationToken)
            {
                return default;
            }

            public async ValueTask ShutdownAsync(CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _shutdownCount);
                ShutdownEntered.TrySetResult(true);

                if (OnShutdown != null)
                    await OnShutdown(cancellationToken).ConfigureAwait(false);

                if (GateShutdown)
                    await _releaseShutdown.Task.ConfigureAwait(false);

                if (ThrowOwnCancellation)
                    throw new OperationCanceledException("plugin-internal cancellation");

                if (WaitForCancellation)
                    await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
