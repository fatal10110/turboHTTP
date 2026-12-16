using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// Client lifecycle edges: a send that observes a disposed client never reaches the transport
    /// without its interceptors (#561), and a constructor that fails composing the interceptor
    /// pipeline leaves no undisposed owned transport (#558).
    /// </summary>
    [TestFixture]
    public class UHttpClientLifecycleTests
    {
        private const string Url = "https://example.test/resource";

        [SetUp]
        public void SetUp()
        {
            HttpTransportFactory.DetachCreatedDefault()?.Dispose();
            HttpTransportFactory.Reset();
        }

        [TearDown]
        public void TearDown()
        {
            // Restore the play-mode registration other fixtures rely on (same as DefaultTransportRegistrationTests).
            HttpTransportFactory.DetachCreatedDefault()?.Dispose();
            HttpTransportFactory.Reset();
            TurboHttpBootstrap.RegisterDefaultTransports();
        }

        // ---- #561 ----

        [Test]
        public void SendBuffered_DisposeAfterThrowIfDisposed_ThrowsObjectDisposed_AndNeverDispatches()
        {
            var transport = new ObservableTransport();
            var interceptor = new CountingInterceptor();
            var client = CreateClient(transport, interceptor);

            ReplayDisposeAfterThrowIfDisposed(client, () =>
            {
                var request = client.Get(Url);
                AssertAsync.ThrowsAsync<ObjectDisposedException>(async () => await client.SendBufferedAsync(request));
            });

            Assert.That(transport.DispatchCount, Is.Zero, "a disposed client must not dispatch to the transport");
            Assert.That(interceptor.InvokeCount, Is.Zero);
        }

        [Test]
        public void SendStreaming_DisposeAfterThrowIfDisposed_ThrowsObjectDisposed_AndNeverDispatches()
        {
            var transport = new ObservableTransport();
            var interceptor = new CountingInterceptor();
            var client = CreateClient(transport, interceptor);

            ReplayDisposeAfterThrowIfDisposed(client, () =>
            {
                var request = client.Get(Url);
                AssertAsync.ThrowsAsync<ObjectDisposedException>(async () => await client.SendStreamingAsync(request));
            });

            Assert.That(transport.DispatchCount, Is.Zero, "a disposed client must not dispatch to the transport");
            Assert.That(interceptor.InvokeCount, Is.Zero);
        }

        [Test]
        public void SendBuffered_LiveClient_RunsInterceptorsBeforeTheTransport()
        {
            var transport = new ObservableTransport();
            var interceptor = new CountingInterceptor();
            using var client = CreateClient(transport, interceptor);

            AssertAsync.ThrowsAsync<UHttpException>(async () => await client.SendBufferedAsync(client.Get(Url)));

            Assert.That(interceptor.InvokeCount, Is.EqualTo(1));
            Assert.That(transport.DispatchCount, Is.EqualTo(1));
        }

        // ---- #558 ----

        [Test]
        public void Constructor_NullInterceptor_CreatesNoTransport()
        {
            var factory = RegisterCountingOptionsFactory();

            Assert.Throws<ArgumentException>(() => new UHttpClient(OwnedTransportOptions(null)));

            AssertEveryCreatedTransportDisposed(factory);
            Assert.That(factory.Created.Count, Is.Zero, "a null entry is rejected before any transport exists");
        }

        [Test]
        public void Constructor_WrapReturnsNull_CreatesNoTransport()
        {
            var factory = RegisterCountingOptionsFactory();

            var error = Assert.Throws<ArgumentException>(
                () => new UHttpClient(OwnedTransportOptions(new WrapInterceptor(WrapBehavior.ReturnNull))));

            StringAssert.Contains("null dispatch function", error.Message);
            AssertEveryCreatedTransportDisposed(factory);
            Assert.That(factory.Created.Count, Is.Zero, "a null Wrap result is rejected before any transport exists");
        }

        [Test]
        public void Constructor_WrapThrows_CreatesNoTransport()
        {
            var factory = RegisterCountingOptionsFactory();

            Assert.Throws<InvalidOperationException>(
                () => new UHttpClient(OwnedTransportOptions(new WrapInterceptor(WrapBehavior.Throw))));

            AssertEveryCreatedTransportDisposed(factory);
            Assert.That(factory.Created.Count, Is.Zero);
        }

        [Test]
        public void Constructor_CompositionFailsAfterOwnedTransportIsCreated_DisposesIt()
        {
            var factory = RegisterCountingOptionsFactory();

            Assert.Throws<InvalidOperationException>(
                () => new UHttpClient(OwnedTransportOptions(new WrapInterceptor(WrapBehavior.ThrowAfterFirstCall))));

            Assert.That(factory.Created.Count, Is.EqualTo(1), "the probe passes, so the owned transport is created");
            AssertEveryCreatedTransportDisposed(factory);
        }

        [TestCase(true, 1)]
        [TestCase(false, 0)]
        public void Constructor_CompositionFailsAfterCallerTransportIsAdopted_DisposesItOnlyWhenOwned(
            bool disposeTransport,
            int expectedDisposeCount)
        {
            var transport = new ObservableTransport();
            var options = new UHttpClientOptions
            {
                Transport = transport,
                DisposeTransport = disposeTransport,
                FollowRedirects = false
            };
            options.Interceptors.Add(new WrapInterceptor(WrapBehavior.ThrowAfterFirstCall));

            Assert.Throws<InvalidOperationException>(() => new UHttpClient(options));

            Assert.That(transport.DisposeCount, Is.EqualTo(expectedDisposeCount));
        }

        // ---- plugin composition keeps a null pipeline meaning "disposed" ----

        [TestCase(WrapBehavior.ReturnNull)]
        [TestCase(WrapBehavior.Throw)]
        public void RegisterPlugin_InterceptorFailsToCompose_IsRejectedAndShutDown_AndSendsKeepTheBasePipeline(
            WrapBehavior behavior)
        {
            var transport = new ObservableTransport();
            var interceptor = new CountingInterceptor();
            using var client = CreateClient(transport, interceptor);
            var plugin = new InterceptorPlugin(new WrapInterceptor(behavior));

            var error = AssertAsync.ThrowsAsync<PluginException>(async () => await client.RegisterPluginAsync(plugin));

            Assert.That(error.Phase, Is.EqualTo("register"));
            Assert.That(client.GetRegisteredPlugins().Count, Is.Zero);
            Assert.That(plugin.ShutdownCount, Is.EqualTo(1), "an initialized plugin that is not registered is shut down");

            AssertAsync.ThrowsAsync<UHttpException>(async () => await client.SendBufferedAsync(client.Get(Url)));
            Assert.That(interceptor.InvokeCount, Is.EqualTo(1), "the send still runs the client's interceptors");
            Assert.That(transport.DispatchCount, Is.EqualTo(1));
        }

        // ---- helpers ----

        private static UHttpClient CreateClient(IHttpTransport transport, IHttpInterceptor interceptor)
        {
            var options = new UHttpClientOptions
            {
                // Not owned, like the shared default transport: Dispose leaves it usable.
                Transport = transport,
                DisposeTransport = false,
                FollowRedirects = false
            };
            options.Interceptors.Add(interceptor);
            return new UHttpClient(options);
        }

        /// <summary>
        /// Disposes the client, then replays the state a racing send sees when Dispose lands right after
        /// its ThrowIfDisposed check passed: _disposed reads 0 while Dispose has already cleared
        /// _pipeline. Deterministic: no threads, no timing.
        /// </summary>
        private static void ReplayDisposeAfterThrowIfDisposed(UHttpClient client, Action send)
        {
            var disposed = typeof(UHttpClient).GetField("_disposed", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(disposed, Is.Not.Null, "UHttpClient._disposed not found");

            client.Dispose();
            disposed.SetValue(client, 0);
            try
            {
                send();
            }
            finally
            {
                disposed.SetValue(client, 1);
            }
        }

        private static UHttpClientOptions OwnedTransportOptions(IHttpInterceptor interceptor)
        {
            // A non-default Http2 option makes the client create (and own) its transport.
            var options = new UHttpClientOptions
            {
                Http2 = new Http2Options { MaxResponseBodySize = 100 * 1024 * 1024 },
                FollowRedirects = false
            };
            options.Interceptors.Add(interceptor);
            return options;
        }

        private static CountingOptionsFactory RegisterCountingOptionsFactory()
        {
            var factory = new CountingOptionsFactory();
            HttpTransportFactory.Register(
                () => throw new AssertionException("the default transport is not used by these tests"),
                _ => throw new AssertionException("the backend factory is not used by these tests"),
                (Func<TlsBackend, ConnectionPoolOptions, Http2Options, StreamingOptions, IHttpTransport>)
                ((_, _, _, _) => factory.Create()));
            return factory;
        }

        private static void AssertEveryCreatedTransportDisposed(CountingOptionsFactory factory)
        {
            for (int i = 0; i < factory.Created.Count; i++)
            {
                Assert.That(factory.Created[i].DisposeCount, Is.EqualTo(1),
                    "an owned transport created by a failed constructor must be disposed exactly once");
            }
        }

        public enum WrapBehavior
        {
            ReturnNull,
            Throw,
            ThrowAfterFirstCall
        }

        private sealed class WrapInterceptor : IHttpInterceptor
        {
            private readonly WrapBehavior _behavior;
            private int _calls;

            public WrapInterceptor(WrapBehavior behavior)
            {
                _behavior = behavior;
            }

            public DispatchFunc Wrap(DispatchFunc next)
            {
                var call = ++_calls;
                switch (_behavior)
                {
                    case WrapBehavior.ReturnNull:
                        return null;
                    case WrapBehavior.ThrowAfterFirstCall when call == 1:
                        return next;
                    default:
                        throw new InvalidOperationException("Wrap failed on call " + call);
                }
            }
        }

        private sealed class CountingInterceptor : IHttpInterceptor
        {
            private int _invokeCount;

            public int InvokeCount => Volatile.Read(ref _invokeCount);

            public DispatchFunc Wrap(DispatchFunc next)
            {
                return (request, handler, context, cancellationToken) =>
                {
                    Interlocked.Increment(ref _invokeCount);
                    return next(request, handler, context, cancellationToken);
                };
            }
        }

        private sealed class ObservableTransport : IHttpTransport
        {
            private int _dispatchCount;
            private int _disposeCount;

            public int DispatchCount => Volatile.Read(ref _dispatchCount);
            public int DisposeCount => Volatile.Read(ref _disposeCount);

            public Task DispatchAsync(
                UHttpRequest request,
                IHttpHandler handler,
                RequestContext context,
                CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref _dispatchCount);
                return Task.FromException(new UHttpException(
                    new UHttpError(UHttpErrorType.NetworkError, "observable transport dispatch")));
            }

            public void Dispose()
            {
                Interlocked.Increment(ref _disposeCount);
            }
        }

        private sealed class CountingOptionsFactory
        {
            public readonly List<ObservableTransport> Created = new List<ObservableTransport>();

            public IHttpTransport Create()
            {
                var transport = new ObservableTransport();
                Created.Add(transport);
                return transport;
            }
        }

        private sealed class InterceptorPlugin : IHttpPlugin
        {
            private readonly IHttpInterceptor _interceptor;
            private int _shutdownCount;

            public InterceptorPlugin(IHttpInterceptor interceptor)
            {
                _interceptor = interceptor;
            }

            public int ShutdownCount => Volatile.Read(ref _shutdownCount);

            public string Name => "lifecycle-test-plugin";
            public string Version => "1.0.0";

            // Every mutation capability, so the context registers the interceptor unwrapped and its own
            // Wrap result reaches the pipeline.
            public PluginCapabilities Capabilities =>
                PluginCapabilities.ObserveRequests |
                PluginCapabilities.MutateRequests |
                PluginCapabilities.MutateResponses |
                PluginCapabilities.HandleErrors |
                PluginCapabilities.AllowRedispatch;

            public ValueTask InitializeAsync(PluginContext context, CancellationToken cancellationToken)
            {
                context.RegisterInterceptor(_interceptor);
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
