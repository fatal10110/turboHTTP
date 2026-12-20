using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #562: <see cref="PluginContext.RegisterInterceptor(IHttpInterceptor, InterceptorPlacement)"/> places a
    /// plugin's interceptor outside or inside the configured interceptors, and the whole chain is validated
    /// after placement. Core-local role interceptors stand in for the module ones (Core cannot reference them).
    /// </summary>
    [TestFixture]
    public class PluginInterceptorPlacementTests
    {
        private const PluginCapabilities AllMutations =
            PluginCapabilities.MutateRequests | PluginCapabilities.MutateResponses |
            PluginCapabilities.HandleErrors | PluginCapabilities.AllowRedispatch;

        [Test]
        public void OutermostContribution_RunsBeforeConfiguredInterceptors_InnermostAfter()
        {
            AssertAsync.Run(async () =>
            {
                var order = new List<string>();
                using var client = CreateClient(new RoleInterceptor("base", InterceptorRole.None, order));
                await client.RegisterPluginAsync(new PlacingPlugin(
                    "plugin",
                    (new RoleInterceptor("inner", InterceptorRole.None, order), InterceptorPlacement.Innermost),
                    (new RoleInterceptor("outer", InterceptorRole.None, order), InterceptorPlacement.Outermost)));

                await SendAsync(client);

                CollectionAssert.AreEqual(new[] { "outer", "base", "inner" }, Snapshot(order));
            });
        }

        [Test]
        public void SeveralPlugins_KeepRegistrationOrderWithinEachPlacement()
        {
            AssertAsync.Run(async () =>
            {
                var order = new List<string>();
                using var client = CreateClient(new RoleInterceptor("base", InterceptorRole.None, order));
                await client.RegisterPluginAsync(new PlacingPlugin(
                    "first",
                    (new RoleInterceptor("first-outer-1", InterceptorRole.None, order), InterceptorPlacement.Outermost),
                    (new RoleInterceptor("first-inner", InterceptorRole.None, order), InterceptorPlacement.Innermost),
                    (new RoleInterceptor("first-outer-2", InterceptorRole.None, order), InterceptorPlacement.Outermost)));
                await client.RegisterPluginAsync(new PlacingPlugin(
                    "second",
                    (new RoleInterceptor("second-outer", InterceptorRole.None, order), InterceptorPlacement.Outermost),
                    (new RoleInterceptor("second-inner", InterceptorRole.None, order), InterceptorPlacement.Innermost)));

                await SendAsync(client);

                CollectionAssert.AreEqual(
                    new[] { "first-outer-1", "first-outer-2", "second-outer", "base", "first-inner", "second-inner" },
                    Snapshot(order));
            });
        }

        [Test]
        public void Unregister_RebuildKeepsThePlacementOfRemainingPlugins()
        {
            AssertAsync.Run(async () =>
            {
                var order = new List<string>();
                using var client = CreateClient(new RoleInterceptor("base", InterceptorRole.None, order));
                await client.RegisterPluginAsync(new PlacingPlugin(
                    "removed",
                    (new RoleInterceptor("removed-outer", InterceptorRole.None, order), InterceptorPlacement.Outermost)));
                await client.RegisterPluginAsync(new PlacingPlugin(
                    "kept",
                    (new RoleInterceptor("kept-outer", InterceptorRole.None, order), InterceptorPlacement.Outermost),
                    (new RoleInterceptor("kept-inner", InterceptorRole.None, order), InterceptorPlacement.Innermost)));

                await client.UnregisterPluginAsync("removed");
                await SendAsync(client);

                CollectionAssert.AreEqual(new[] { "kept-outer", "base", "kept-inner" }, Snapshot(order));
            });
        }

        [Test]
        public void OutermostAuthRole_OutsideConfiguredCacheRole_IsAccepted()
        {
            AssertAsync.Run(async () =>
            {
                var order = new List<string>();
                using var client = CreateClient(new RoleInterceptor("cache", InterceptorRole.Cache, order));
                // Not every capability: the wrapper must keep the role and the placement.
                var plugin = new PlacingPlugin(
                    "auth",
                    PluginCapabilities.MutateRequests | PluginCapabilities.MutateResponses,
                    (new RoleInterceptor("auth", InterceptorRole.Auth, order), InterceptorPlacement.Outermost));

                await client.RegisterPluginAsync(plugin);
                await SendAsync(client);

                Assert.AreEqual(1, client.GetRegisteredPlugins().Count);
                Assert.AreEqual(0, plugin.ShutdownCount);
                CollectionAssert.AreEqual(new[] { "auth", "cache" }, Snapshot(order));
            });
        }

        [Test]
        public void InnermostAuthRole_InsideConfiguredCacheRole_IsRejected_AndTheMessageNamesThePlacement()
        {
            AssertAsync.Run(async () =>
            {
                using var client = CreateClient(new RoleInterceptor("cache", InterceptorRole.Cache, null));
                var plugin = new PlacingPlugin(
                    "auth",
                    (new RoleInterceptor("auth", InterceptorRole.Auth, null), InterceptorPlacement.Innermost));

                var error = await TestHelpers.AssertThrowsAsync<PluginException>(() => client.RegisterPluginAsync(plugin));

                StringAssert.Contains("InterceptorPlacement.Outermost", error.Message);
                Assert.AreEqual(0, client.GetRegisteredPlugins().Count);
                Assert.AreEqual(1, plugin.ShutdownCount, "an initialized but rejected plugin must be shut down");
            });
        }

        [Test]
        public void OutermostCacheRole_OutsideConfiguredAuthRole_IsRejected_AfterPlacement()
        {
            AssertAsync.Run(async () =>
            {
                var order = new List<string>();
                using var client = CreateClient(new RoleInterceptor("auth", InterceptorRole.Auth, order));
                var plugin = new PlacingPlugin(
                    "cache",
                    (new RoleInterceptor("cache", InterceptorRole.Cache, order), InterceptorPlacement.Outermost));

                await TestHelpers.AssertThrowsAsync<PluginException>(() => client.RegisterPluginAsync(plugin));

                Assert.AreEqual(0, client.GetRegisteredPlugins().Count);
                Assert.AreEqual(1, plugin.ShutdownCount);
                await SendAsync(client);
                CollectionAssert.AreEqual(new[] { "auth" }, Snapshot(order), "the rejected contribution never joins the pipeline");
            });
        }

        [Test]
        public void UndefinedPlacement_IsRejected_AndTheContextStaysUsable()
        {
            AssertAsync.Run(async () =>
            {
                var order = new List<string>();
                using var client = CreateClient();
                Exception placementError = null;
                var plugin = new CallbackPlugin("callback", context =>
                {
                    try
                    {
                        context.RegisterInterceptor(new RoleInterceptor("bad", InterceptorRole.None, order), (InterceptorPlacement)42);
                    }
                    catch (Exception ex)
                    {
                        placementError = ex;
                    }

                    context.RegisterInterceptor(new RoleInterceptor("good", InterceptorRole.None, order), InterceptorPlacement.Outermost);
                });

                await client.RegisterPluginAsync(plugin);
                await SendAsync(client);

                Assert.IsInstanceOf<ArgumentOutOfRangeException>(placementError);
                CollectionAssert.AreEqual(new[] { "good" }, Snapshot(order));
                Assert.Throws<InvalidOperationException>(
                    () => plugin.Context.RegisterInterceptor(null, (InterceptorPlacement)42),
                    "the sealed check comes first, whatever the arguments");
            });
        }

        private static UHttpClient CreateClient(params IHttpInterceptor[] interceptors)
        {
            return new UHttpClient(new UHttpClientOptions
            {
                Transport = new MockTransport(),
                DisposeTransport = true,
                FollowRedirects = false,
                Interceptors = new List<IHttpInterceptor>(interceptors)
            });
        }

        private static async Task SendAsync(UHttpClient client)
        {
            using var response = await client.Get("https://example.test/placement").SendBufferedAsync();
        }

        private static string[] Snapshot(List<string> order)
        {
            lock (order)
                return order.ToArray();
        }

        private sealed class RoleInterceptor : IHttpInterceptor, IInterceptorRole
        {
            private readonly string _name;
            private readonly List<string> _order;

            public RoleInterceptor(string name, InterceptorRole role, List<string> order)
            {
                _name = name;
                Role = role;
                _order = order;
            }

            public InterceptorRole Role { get; }

            public DispatchFunc Wrap(DispatchFunc next)
            {
                return (request, handler, context, cancellationToken) =>
                {
                    if (_order != null)
                    {
                        lock (_order)
                            _order.Add(_name);
                    }

                    return next(request, handler, context, cancellationToken);
                };
            }
        }

        private sealed class PlacingPlugin : IHttpPlugin
        {
            private readonly (IHttpInterceptor Interceptor, InterceptorPlacement Placement)[] _contributions;
            private int _shutdownCount;

            public PlacingPlugin(string name, params (IHttpInterceptor, InterceptorPlacement)[] contributions)
                : this(name, AllMutations, contributions)
            {
            }

            public PlacingPlugin(
                string name,
                PluginCapabilities capabilities,
                params (IHttpInterceptor, InterceptorPlacement)[] contributions)
            {
                Name = name;
                Capabilities = capabilities;
                _contributions = contributions;
            }

            public string Name { get; }
            public string Version => "1.0.0";
            public PluginCapabilities Capabilities { get; }
            public int ShutdownCount => Volatile.Read(ref _shutdownCount);

            public ValueTask InitializeAsync(PluginContext context, CancellationToken cancellationToken)
            {
                for (int i = 0; i < _contributions.Length; i++)
                    context.RegisterInterceptor(_contributions[i].Interceptor, _contributions[i].Placement);
                return default;
            }

            public ValueTask ShutdownAsync(CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _shutdownCount);
                return default;
            }
        }

        private sealed class CallbackPlugin : IHttpPlugin
        {
            private readonly Action<PluginContext> _initialize;

            public CallbackPlugin(string name, Action<PluginContext> initialize)
            {
                Name = name;
                _initialize = initialize;
            }

            public string Name { get; }
            public string Version => "1.0.0";
            public PluginCapabilities Capabilities => AllMutations;
            public PluginContext Context { get; private set; }

            public ValueTask InitializeAsync(PluginContext context, CancellationToken cancellationToken)
            {
                Context = context;
                _initialize(context);
                return default;
            }

            public ValueTask ShutdownAsync(CancellationToken cancellationToken)
            {
                return default;
            }
        }
    }
}
