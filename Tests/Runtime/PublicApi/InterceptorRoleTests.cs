using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.PublicApi
{
    /// <summary>
    /// A customer's interceptors take part in the client's order checks by declaring a role through
    /// <see cref="IInterceptorRole"/> (#793). No built-in interceptor is used: both sides of every order are
    /// written here.
    /// </summary>
    [TestFixture]
    public class InterceptorRoleTests
    {
        private const PluginCapabilities AllMutations =
            PluginCapabilities.MutateRequests | PluginCapabilities.MutateResponses |
            PluginCapabilities.HandleErrors | PluginCapabilities.AllowRedispatch;

        [TestCase(InterceptorRole.Cache, InterceptorRole.Auth)]
        [TestCase(InterceptorRole.Cache, InterceptorRole.Redirect)]
        [TestCase(InterceptorRole.Cache, InterceptorRole.Cookie)]
        [TestCase(InterceptorRole.Concurrency, InterceptorRole.Retry)]
        public void Constructor_RejectsAnUnsafeOrder_AndAcceptsTheReverse(InterceptorRole outer, InterceptorRole inner)
        {
            var log = new List<string>();

            var error = Assert.Throws<ArgumentException>(() =>
                CreateClient(log, new FirstInterceptor(outer, log), new SecondInterceptor(inner, log)).Dispose());

            Assert.AreEqual("options", error.ParamName);
            StringAssert.Contains(nameof(FirstInterceptor) + " (index 0)", error.Message);
            StringAssert.Contains(nameof(SecondInterceptor) + " (index 1)", error.Message);

            AssertAsync.Run(async () =>
            {
                using var client = CreateClient(
                    log, new SecondInterceptor(inner, log), new FirstInterceptor(outer, log));

                await SendAsync(client);

                CollectionAssert.AreEqual(
                    new[] { nameof(SecondInterceptor), nameof(FirstInterceptor), "transport" }, log);
            });
        }

        // The control for the test above: only the declared roles make the client reject the order.
        [TestCase(InterceptorRole.None, InterceptorRole.Auth)]
        [TestCase(InterceptorRole.Cache, InterceptorRole.None)]
        public void Constructor_AcceptsTheSameOrder_WhenOneRoleIsNone(InterceptorRole outer, InterceptorRole inner)
        {
            AssertAsync.Run(async () =>
            {
                var log = new List<string>();
                using var client = CreateClient(
                    log, new FirstInterceptor(outer, log), new SecondInterceptor(inner, log));

                await SendAsync(client);

                CollectionAssert.AreEqual(
                    new[] { nameof(FirstInterceptor), nameof(SecondInterceptor), "transport" }, log);
            });
        }

        // MutateRequests alone: the client wraps the contribution in a guard, which must keep the role.
        [TestCase(PluginCapabilities.MutateRequests)]
        [TestCase(AllMutations)]
        public void Plugin_ThatPlacesAnInterceptorUnsafely_IsRejected(PluginCapabilities capabilities)
        {
            var log = new List<string>();
            using var client = CreateClient(log, new FirstInterceptor(InterceptorRole.Cache, log));
            var plugin = new OneInterceptorPlugin(
                capabilities, new SecondInterceptor(InterceptorRole.Auth, log), InterceptorPlacement.Innermost);

            var error = AssertAsync.ThrowsAsync<PluginException>(
                async () => await client.RegisterPluginAsync(plugin));

            Assert.AreEqual(plugin.Name, error.PluginName);
            Assert.AreEqual("register", error.Phase);
            StringAssert.Contains("Interceptor order rejected", error.Message);
            Assert.AreEqual(1, plugin.ShutdownCount);
            Assert.AreEqual(0, client.GetRegisteredPlugins().Count);

            // The client keeps its previous pipeline.
            AssertAsync.Run(() => SendAsync(client));
            CollectionAssert.AreEqual(new[] { nameof(FirstInterceptor), "transport" }, log);
        }

        [TestCase(PluginCapabilities.MutateRequests)]
        [TestCase(AllMutations)]
        public void Plugin_ThatPlacesTheSameInterceptorSafely_IsAccepted(PluginCapabilities capabilities)
        {
            AssertAsync.Run(async () =>
            {
                var log = new List<string>();
                using var client = CreateClient(log, new FirstInterceptor(InterceptorRole.Cache, log));
                var plugin = new OneInterceptorPlugin(
                    capabilities, new SecondInterceptor(InterceptorRole.Auth, log), InterceptorPlacement.Outermost);

                await client.RegisterPluginAsync(plugin);
                await SendAsync(client);

                Assert.AreEqual(1, client.GetRegisteredPlugins().Count);
                Assert.AreEqual(0, plugin.ShutdownCount);
                CollectionAssert.AreEqual(
                    new[] { nameof(SecondInterceptor), nameof(FirstInterceptor), "transport" }, log);
            });
        }

        private static UHttpClient CreateClient(List<string> log, params IHttpInterceptor[] interceptors)
        {
            var options = new UHttpClientOptions
            {
                Transport = new LambdaTransport(async (request, handler, context, ct) =>
                {
                    log.Add("transport");
                    handler.OnRequestStart(request, context);
                    await handler.OnResponseStartAsync(200, HttpHeaders.Empty, new ProbeResponseBody(), context);
                }),
                DisposeTransport = true
            };
            foreach (var interceptor in interceptors)
                options.Interceptors.Add(interceptor);
            return new UHttpClient(options);
        }

        private static async Task SendAsync(UHttpClient client)
        {
            using var response = await client.Get(PublicApiClient.Url).SendBufferedAsync();
            Assert.AreEqual(200, (int)response.StatusCode);
        }

        /// <summary>Declares a role and logs its own type name, the name the order check reports, per request.</summary>
        private abstract class RoleInterceptor : IHttpInterceptor, IInterceptorRole
        {
            private readonly List<string> _log;

            protected RoleInterceptor(InterceptorRole role, List<string> log)
            {
                Role = role;
                _log = log;
            }

            public InterceptorRole Role { get; }

            public DispatchFunc Wrap(DispatchFunc next) => (request, handler, context, ct) =>
            {
                _log.Add(GetType().Name);
                return next(request, handler, context, ct);
            };
        }

        private sealed class FirstInterceptor : RoleInterceptor
        {
            internal FirstInterceptor(InterceptorRole role, List<string> log) : base(role, log)
            {
            }
        }

        private sealed class SecondInterceptor : RoleInterceptor
        {
            internal SecondInterceptor(InterceptorRole role, List<string> log) : base(role, log)
            {
            }
        }

        private sealed class OneInterceptorPlugin : IHttpPlugin
        {
            private readonly IHttpInterceptor _interceptor;
            private readonly InterceptorPlacement _placement;
            private int _shutdownCount;

            internal OneInterceptorPlugin(
                PluginCapabilities capabilities, IHttpInterceptor interceptor, InterceptorPlacement placement)
            {
                Capabilities = capabilities;
                _interceptor = interceptor;
                _placement = placement;
            }

            public string Name => "customer-plugin";
            public string Version => "1.0.0";
            public PluginCapabilities Capabilities { get; }
            internal int ShutdownCount => Volatile.Read(ref _shutdownCount);

            public ValueTask InitializeAsync(PluginContext context, CancellationToken cancellationToken)
            {
                context.RegisterInterceptor(_interceptor, _placement);
                return default;
            }

            public ValueTask ShutdownAsync(CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _shutdownCount);
                return default;
            }
        }
    }
}
