using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;
using TurboHTTP.Tests;

namespace TurboHTTP.Tests.Core
{
    [TestFixture]
    public class PluginRegistryTests
    {
        [Test]
        public void Register_InitializeOnce()
        {
            Task.Run(async () =>
            {
                using var client = CreateClient();
                var plugin = new InterceptorPlugin("dup", new RecordingInterceptor("P"));

                await client.RegisterPluginAsync(plugin);

                await TestHelpers.AssertThrowsAsync<PluginException>(async () =>
                {
                    await client.RegisterPluginAsync(plugin);
                });
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void InitFailure_RollsBackContributions()
        {
            Task.Run(async () =>
            {
                var recorder = new List<string>();
                using var client = CreateClient(recorder);

                var plugin = new FailingInitPlugin(
                    "failing",
                    PluginCapabilities.MutateRequests | PluginCapabilities.MutateResponses,
                    new RecordingInterceptor("Failing", recorder));

                await TestHelpers.AssertThrowsAsync<PluginException>(async () =>
                {
                    await client.RegisterPluginAsync(plugin);
                });

                await client.Get("https://example.test/after-fail").SendBufferedAsync();

                Assert.IsEmpty(recorder);
                Assert.AreEqual(0, client.GetRegisteredPlugins().Count);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void CapabilityGating_BlocksForbiddenAccess()
        {
            Task.Run(async () =>
            {
                using var client = CreateClient();
                var plugin = new InterceptorPlugin(
                    "forbidden",
                    new RecordingInterceptor("Nope"),
                    capabilities: PluginCapabilities.None);

                await TestHelpers.AssertThrowsAsync<PluginException>(async () =>
                {
                    await client.RegisterPluginAsync(plugin);
                });
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void ReadOnlyCapability_AllowsObserverInterceptor()
        {
            Task.Run(async () =>
            {
                var recorder = new List<string>();
                using var client = CreateClient(recorder);
                var plugin = new InterceptorPlugin(
                    "observer",
                    new RecordingInterceptor("Observer", recorder),
                    capabilities: PluginCapabilities.ReadOnlyMonitoring);

                await client.RegisterPluginAsync(plugin);
                await client.Get("https://example.test/observe").SendBufferedAsync();

                CollectionAssert.AreEqual(new[] { "Observer:req", "Observer:res" }, recorder);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void ReadOnlyCapability_BlocksMutationAtRuntime()
        {
            Task.Run(async () =>
            {
                using var client = CreateClient();
                var plugin = new InterceptorPlugin(
                    "observer-mutating",
                    new MutatingRequestInterceptor(),
                    capabilities: PluginCapabilities.ObserveRequests);

                await client.RegisterPluginAsync(plugin);
                var ex = await TestHelpers.AssertThrowsAsync<UHttpException>(async () =>
                {
                    await client.Get("https://example.test/mutate").SendBufferedAsync();
                });

                Assert.AreEqual(UHttpErrorType.Unknown, ex.HttpError.Type);
                Assert.IsInstanceOf<PluginException>(ex.HttpError.InnerException);
                StringAssert.Contains("MutateRequests capability", ex.HttpError.Message);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void Unregister_RemovesHooks()
        {
            Task.Run(async () =>
            {
                var recorder = new List<string>();
                using var client = CreateClient(recorder);
                var plugin = new InterceptorPlugin("hook", new RecordingInterceptor("Hook", recorder));

                await client.RegisterPluginAsync(plugin);
                await client.Get("https://example.test/one").SendBufferedAsync();

                Assert.AreEqual(2, recorder.Count); // req + res

                await client.UnregisterPluginAsync("hook");
                await client.Get("https://example.test/two").SendBufferedAsync();

                Assert.AreEqual(2, recorder.Count);
                Assert.AreEqual(0, client.GetRegisteredPlugins().Count);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void Ordering_Deterministic()
        {
            Task.Run(async () =>
            {
                var recorder = new List<string>();
                using var client = CreateClient(recorder);

                await client.RegisterPluginAsync(new InterceptorPlugin("p1", new RecordingInterceptor("A", recorder)));
                await client.RegisterPluginAsync(new InterceptorPlugin("p2", new RecordingInterceptor("B", recorder)));
                await client.RegisterPluginAsync(new InterceptorPlugin("p3", new RecordingInterceptor("C", recorder)));

                await client.Get("https://example.test/order").SendBufferedAsync();

                CollectionAssert.AreEqual(
                    new[]
                    {
                        "A:req",
                        "B:req",
                        "C:req",
                        "C:res",
                        "B:res",
                        "A:res"
                    },
                    recorder);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void ReadOnlyPlugin_NotBlamedForDownstreamMutation()
        {
            Task.Run(async () =>
            {
                using var client = CreateClient();

                await client.RegisterPluginAsync(new InterceptorPlugin(
                    "observer",
                    new RecordingInterceptor("Observer"),
                    capabilities: PluginCapabilities.ObserveRequests));
                await client.RegisterPluginAsync(new InterceptorPlugin(
                    "mutator",
                    new MutatingRequestInterceptor(),
                    capabilities: PluginCapabilities.MutateRequests | PluginCapabilities.MutateResponses));

                using var response = await client.Get("https://example.test/ordered-capabilities").SendBufferedAsync();
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void NoPlugins_FastPath()
        {
            Task.Run(async () =>
            {
                using var client = CreateClient();
                var response = await client.Get("https://example.test/no-plugins").SendBufferedAsync();

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual(0, client.GetRegisteredPlugins().Count);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void ShutdownTimeout_Handled()
        {
            Task.Run(async () =>
            {
                using var client = new UHttpClient(new UHttpClientOptions
                {
                    Transport = new MockTransport(),
                    DisposeTransport = true,
                    PluginShutdownTimeout = TimeSpan.FromMilliseconds(20)
                });

                await client.RegisterPluginAsync(new SlowShutdownPlugin("slow"));

                await TestHelpers.AssertThrowsAsync<PluginException>(async () =>
                {
                    await client.UnregisterPluginAsync("slow");
                });

                Assert.AreEqual(0, client.GetRegisteredPlugins().Count);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void OptionsSnapshot_IsolatedFromClientOptions()
        {
            Task.Run(async () =>
            {
                using var client = new UHttpClient(new UHttpClientOptions
                {
                    Transport = new MockTransport(),
                    DisposeTransport = true,
                    DefaultTimeout = TimeSpan.FromSeconds(30)
                });

                var plugin = new OptionsSnapshotMutationPlugin("snapshot");
                await client.RegisterPluginAsync(plugin);

                Assert.IsTrue(plugin.MutationPersistedWithinPluginContext);
                Assert.AreEqual(TimeSpan.FromSeconds(30), client.GetOptionsSnapshot().DefaultTimeout);
            }).GetAwaiter().GetResult();
        }

        // ---- #559: the lifecycle gate is not held during InitializeAsync; caller cancellation passes through ----

        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

        [Test]
        public void Register_CallerCancelsDuringInitialize_ThrowsOperationCanceled_AndDoesNotRegister()
        {
            Task.Run(async () =>
            {
                using var client = CreateClient();
                using var cts = new CancellationTokenSource();
                var plugin = new ControlledPlugin("cancelled") { WaitForCancellation = true };

                var register = client.RegisterPluginAsync(plugin, cts.Token);
                await TestHelpers.AssertCompletesWithinAsync(plugin.InitializeEntered.Task, Bound, "InitializeAsync not entered");
                cts.Cancel();

                // Before #559 the caller's own cancellation surfaced as PluginException("initialize").
                await TestHelpers.AssertThrowsInstanceOfAsync<OperationCanceledException>(
                    () => TestHelpers.AssertCompletesWithinAsync(register, Bound, "registration did not end"));
                Assert.AreEqual(0, client.GetRegisteredPlugins().Count);
                Assert.Throws<InvalidOperationException>(
                    () => plugin.Context.RegisterInterceptor(new RecordingInterceptor("late")),
                    "a cancelled initialization seals the context (#543)");
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void Register_PluginOwnCancellation_WithoutCallerCancellation_IsStillPluginException()
        {
            Task.Run(async () =>
            {
                using var client = CreateClient();
                var plugin = new ControlledPlugin("own-cancel") { ThrowOwnCancellation = true };
                plugin.ReleaseInitialize();

                var error = await TestHelpers.AssertThrowsAsync<PluginException>(
                    () => client.RegisterPluginAsync(plugin));

                Assert.IsInstanceOf<OperationCanceledException>(error.InnerException);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void Register_FromOwnInitialize_IsSupported_AndDoesNotDeadlock()
        {
            Task.Run(async () =>
            {
                var recorder = new List<string>();
                using var client = CreateClient();
                var dependency = new InterceptorPlugin("dependency", new RecordingInterceptor("Dependency", recorder));
                var composite = new ControlledPlugin("composite", new RecordingInterceptor("Composite", recorder))
                {
                    OnInitialize = ct => client.RegisterPluginAsync(dependency, ct)
                };
                composite.ReleaseInitialize();

                // Before #559 the nested call waited forever on the gate its caller held.
                await TestHelpers.AssertCompletesWithinAsync(
                    client.RegisterPluginAsync(composite),
                    Bound,
                    "a registration from InitializeAsync deadlocked");

                var plugins = client.GetRegisteredPlugins();
                Assert.AreEqual(2, plugins.Count);
                Assert.AreEqual("dependency", plugins[0].Name, "the dependency completes its registration first");
                Assert.AreEqual("composite", plugins[1].Name);

                await client.Get("https://example.test/nested").SendBufferedAsync();
                Assert.AreEqual(
                    new[] { "Dependency:req", "Composite:req", "Composite:res", "Dependency:res" },
                    recorder.ToArray());
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void Register_WhileAnotherPluginInitializes_IsNotBlocked_AndSameNameIsRejected()
        {
            Task.Run(async () =>
            {
                using var client = CreateClient();
                var slow = new ControlledPlugin("slow");
                var slowRegister = client.RegisterPluginAsync(slow);
                await TestHelpers.AssertCompletesWithinAsync(slow.InitializeEntered.Task, Bound, "InitializeAsync not entered");

                var other = new InterceptorPlugin("other", new RecordingInterceptor("Other"));
                await TestHelpers.AssertCompletesWithinAsync(
                    client.RegisterPluginAsync(other),
                    Bound,
                    "a registration waited for another plugin's InitializeAsync");

                var duplicate = new ControlledPlugin("SLOW");
                duplicate.ReleaseInitialize();
                await TestHelpers.AssertThrowsAsync<PluginException>(() => client.RegisterPluginAsync(duplicate));
                Assert.AreEqual(0, duplicate.InitializeCount, "a name being registered is reserved");

                slow.ReleaseInitialize();
                await TestHelpers.AssertCompletesWithinAsync(slowRegister, Bound, "registration did not end");
                Assert.AreEqual(2, client.GetRegisteredPlugins().Count);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void Unregister_WhileRegistrationInitializes_Throws_AndRegistrationStillCompletes()
        {
            Task.Run(async () =>
            {
                using var client = CreateClient();
                var slow = new ControlledPlugin("slow");
                var register = client.RegisterPluginAsync(slow);
                await TestHelpers.AssertCompletesWithinAsync(slow.InitializeEntered.Task, Bound, "InitializeAsync not entered");

                // Not a silent success: the plugin is committed when its initialization completes.
                var ex = await TestHelpers.AssertThrowsAsync<PluginException>(() => client.UnregisterPluginAsync("SLOW"));
                Assert.AreEqual("unregister", ex.Phase);
                Assert.AreEqual("SLOW", ex.PluginName);

                slow.ReleaseInitialize();
                await TestHelpers.AssertCompletesWithinAsync(register, Bound, "registration did not end");
                Assert.AreEqual(1, client.GetRegisteredPlugins().Count);

                // Once registered it unregisters normally; an unknown name is still ignored.
                await client.UnregisterPluginAsync("slow");
                await client.UnregisterPluginAsync("slow");
                Assert.AreEqual(0, client.GetRegisteredPlugins().Count);
            }).GetAwaiter().GetResult();
        }

        // ---- #543: the context is sealed once InitializeAsync ends ----

        [Test]
        public void LateRegisterInterceptor_Throws_AndInstallsNoInterceptor()
        {
            Task.Run(async () =>
            {
                var recorder = new List<string>();
                using var client = CreateClient();
                var keeper = new ControlledPlugin("keeper", new RecordingInterceptor("Keeper", recorder));
                keeper.ReleaseInitialize();
                await client.RegisterPluginAsync(keeper);

                Assert.Throws<InvalidOperationException>(
                    () => keeper.Context.RegisterInterceptor(new RecordingInterceptor("Late", recorder)));
                Assert.Throws<InvalidOperationException>(
                    () => keeper.Context.RegisterInterceptor(null),
                    "a sealed context rejects a late call before validating its argument");

                // A rebuild of the pipeline (another plugin registers and unregisters) must not pick it up either.
                await client.RegisterPluginAsync(new InterceptorPlugin("other", new RecordingInterceptor("Other")));
                await client.UnregisterPluginAsync("other");
                await client.Get("https://example.test/late").SendBufferedAsync();

                Assert.AreEqual(new[] { "Keeper:req", "Keeper:res" }, recorder.ToArray());
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void FailedInitialize_SealsTheContext()
        {
            Task.Run(async () =>
            {
                using var client = CreateClient();
                var plugin = new ControlledPlugin("failing") { FailInitialize = true };
                plugin.ReleaseInitialize();

                await TestHelpers.AssertThrowsAsync<PluginException>(() => client.RegisterPluginAsync(plugin));

                Assert.Throws<InvalidOperationException>(
                    () => plugin.Context.RegisterInterceptor(new RecordingInterceptor("late")));
            }).GetAwaiter().GetResult();
        }

        private static UHttpClient CreateClient(List<string> recorder = null)
        {
            var transport = new MockTransport((request, context, ct) =>
            {
                return Task.FromResult(new UHttpResponse(
                    HttpStatusCode.OK,
                    new HttpHeaders(),
                    Array.Empty<byte>(),
                    context.Elapsed,
                    request));
            });

            return new UHttpClient(new UHttpClientOptions
            {
                Transport = transport,
                DisposeTransport = true
            });
        }

        private sealed class InterceptorPlugin : IHttpPlugin
        {
            private readonly IHttpInterceptor _interceptor;
            private readonly PluginCapabilities _capabilities;

            public InterceptorPlugin(
                string name,
                IHttpInterceptor interceptor,
                PluginCapabilities capabilities = PluginCapabilities.MutateRequests | PluginCapabilities.MutateResponses)
            {
                Name = name;
                _interceptor = interceptor;
                _capabilities = capabilities;
            }

            public string Name { get; }
            public string Version => "1.0.0";
            public PluginCapabilities Capabilities => _capabilities;

            public ValueTask InitializeAsync(PluginContext context, CancellationToken cancellationToken)
            {
                context.RegisterInterceptor(_interceptor);
                return default;
            }

            public ValueTask ShutdownAsync(CancellationToken cancellationToken)
            {
                return default;
            }
        }

        // Keeps its context; InitializeAsync registers the optional interceptor, runs OnInitialize, then waits
        // for ReleaseInitialize (or for the token when WaitForCancellation is set).
        private sealed class ControlledPlugin : IHttpPlugin
        {
            private readonly IHttpInterceptor _interceptor;
            private readonly TaskCompletionSource<bool> _release =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _initializeCount;

            public ControlledPlugin(string name, IHttpInterceptor interceptor = null)
            {
                Name = name;
                _interceptor = interceptor;
            }

            public string Name { get; }
            public string Version => "1.0.0";
            public PluginCapabilities Capabilities =>
                PluginCapabilities.MutateRequests | PluginCapabilities.MutateResponses;

            public Func<CancellationToken, Task> OnInitialize { get; set; }
            public bool WaitForCancellation { get; set; }
            public bool ThrowOwnCancellation { get; set; }
            public bool FailInitialize { get; set; }
            public TaskCompletionSource<bool> InitializeEntered { get; } =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            public int InitializeCount => Volatile.Read(ref _initializeCount);
            public PluginContext Context { get; private set; }

            public void ReleaseInitialize() => _release.TrySetResult(true);

            public async ValueTask InitializeAsync(PluginContext context, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _initializeCount);
                Context = context;
                if (_interceptor != null)
                    context.RegisterInterceptor(_interceptor);
                if (OnInitialize != null)
                    await OnInitialize(cancellationToken).ConfigureAwait(false);

                InitializeEntered.TrySetResult(true);
                if (WaitForCancellation)
                    await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                else
                    await _release.Task.ConfigureAwait(false);

                if (ThrowOwnCancellation)
                    throw new OperationCanceledException("The plugin's own operation was cancelled.");
                if (FailInitialize)
                    throw new InvalidOperationException("Simulated initialization failure.");
            }

            public ValueTask ShutdownAsync(CancellationToken cancellationToken)
            {
                return default;
            }
        }

        private sealed class FailingInitPlugin : IHttpPlugin
        {
            private readonly PluginCapabilities _capabilities;
            private readonly IHttpInterceptor _interceptor;

            public FailingInitPlugin(string name, PluginCapabilities capabilities, IHttpInterceptor interceptor)
            {
                Name = name;
                _capabilities = capabilities;
                _interceptor = interceptor;
            }

            public string Name { get; }
            public string Version => "1.0.0";
            public PluginCapabilities Capabilities => _capabilities;

            public ValueTask InitializeAsync(PluginContext context, CancellationToken cancellationToken)
            {
                context.RegisterInterceptor(_interceptor);
                throw new InvalidOperationException("init failed");
            }

            public ValueTask ShutdownAsync(CancellationToken cancellationToken)
            {
                return default;
            }
        }

        private sealed class SlowShutdownPlugin : IHttpPlugin
        {
            public SlowShutdownPlugin(string name)
            {
                Name = name;
            }

            public string Name { get; }
            public string Version => "1.0.0";
            public PluginCapabilities Capabilities => PluginCapabilities.MutateRequests | PluginCapabilities.MutateResponses;

            public ValueTask InitializeAsync(PluginContext context, CancellationToken cancellationToken)
            {
                context.RegisterInterceptor(new RecordingInterceptor("slow"));
                return default;
            }

            public async ValueTask ShutdownAsync(CancellationToken cancellationToken)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            }
        }

        private sealed class OptionsSnapshotMutationPlugin : IHttpPlugin
        {
            public OptionsSnapshotMutationPlugin(string name)
            {
                Name = name;
            }

            public string Name { get; }
            public string Version => "1.0.0";
            public PluginCapabilities Capabilities => PluginCapabilities.None;
            public bool MutationPersistedWithinPluginContext { get; private set; }

            public ValueTask InitializeAsync(PluginContext context, CancellationToken cancellationToken)
            {
                var snapshot = context.OptionsSnapshot;
                snapshot.DefaultTimeout = TimeSpan.FromSeconds(1);
                MutationPersistedWithinPluginContext = context.OptionsSnapshot.DefaultTimeout == TimeSpan.FromSeconds(1);
                return default;
            }

            public ValueTask ShutdownAsync(CancellationToken cancellationToken)
            {
                return default;
            }
        }

        private sealed class RecordingInterceptor : IHttpInterceptor
        {
            private readonly string _name;
            private readonly List<string> _recorder;

            public RecordingInterceptor(string name, List<string> recorder = null)
            {
                _name = name;
                _recorder = recorder;
            }

            public DispatchFunc Wrap(DispatchFunc next)
            {
                return async (request, handler, context, cancellationToken) =>
                {
                    _recorder?.Add(_name + ":req");
                    await next(request, handler, context, cancellationToken).ConfigureAwait(false);
                    _recorder?.Add(_name + ":res");
                };
            }
        }

        private sealed class MutatingRequestInterceptor : IHttpInterceptor
        {
            public DispatchFunc Wrap(DispatchFunc next)
            {
                return (request, handler, context, cancellationToken) =>
                {
                    request.WithTimeout(TimeSpan.FromSeconds(42));
                    context.UpdateRequest(request);
                    return next(request, handler, context, cancellationToken);
                };
            }
        }
    }
}
