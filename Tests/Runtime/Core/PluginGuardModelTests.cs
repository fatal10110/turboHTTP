using System;
using System.Buffers;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// The plugin capability guard protects against accidents (#542): it compares the request body by object and
    /// length, builds signatures only for an active guard, and wraps the plugin's interceptor once per pipeline
    /// build (#546) while it still attributes every dispatch to its own request.
    /// </summary>
    [TestFixture]
    public class PluginGuardModelTests
    {
        private const PluginCapabilities ReadOnly = PluginCapabilities.ObserveRequests;

        [TestCase(false)]
        [TestCase(true)]
        public void ReadOnlyPlugin_NeverReadsRequestBodyBytes(bool ownedMemory)
        {
            AssertAsync.Run(async () =>
            {
                using var memory = new CountingMemoryManager(new byte[64]);
                using var client = CreateClient(RespondAsync);
                await client.RegisterPluginAsync(new InterceptorPlugin(new WrappingInterceptor(), ReadOnly));

                var request = client.Post("https://example.test/upload").WithContentInternal(ownedMemory
                    ? (UHttpRequestBody)new OwnedMemoryRequestBody(memory, 64)
                    : new BufferedRequestBody(memory.Memory));
                using var response = await request.SendBufferedAsync();

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual(0, memory.SpanReads, "the guard must not hash the body bytes");
            });
        }

        [Test]
        public void ReadOnlyPlugin_OverwritingBodyBytesInPlace_IsNotNoticed()
        {
            AssertAsync.Run(async () =>
            {
                var bytes = new byte[] { 1, 2, 3 };
                using var client = CreateClient(RespondAsync);
                await client.RegisterPluginAsync(new InterceptorPlugin(
                    new WrappingInterceptor(beforeNext: _ => bytes[1] = 9),
                    ReadOnly));

                using var response = await client.Post("https://example.test/overwrite").WithBody(bytes).SendBufferedAsync();

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            });
        }

        [Test]
        public void ReadOnlyPlugin_ReplacingTheBodyWithEqualBytes_IsRejected()
        {
            AssertAsync.Run(async () =>
            {
                using var client = CreateClient(RespondAsync);
                await client.RegisterPluginAsync(new InterceptorPlugin(
                    new WrappingInterceptor(beforeNext: request => request.WithBody(new byte[] { 1, 2, 3 })),
                    ReadOnly));

                await AssertPluginRejectedAsync(
                    () => client.Post("https://example.test/replace-body").WithBody(new byte[] { 1, 2, 3 }).SendBufferedAsync(),
                    "in-place request mutation");
            });
        }

        [Test]
        public void InactiveGuards_BuildNoSignature()
        {
            AssertAsync.Run(async () =>
            {
                var probe = new HashCountingValue();
                using var client = CreateClient(RespondAsync);
                // Still guarded: HandleErrors and AllowRedispatch are missing.
                await client.RegisterPluginAsync(new InterceptorPlugin(
                    new WrappingInterceptor(),
                    PluginCapabilities.MutateRequests | PluginCapabilities.MutateResponses));

                using var response = await client.Get("https://example.test/no-signature")
                    .WithMetadata("probe", probe)
                    .SendBufferedAsync();

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual(0, probe.HashCalls, "no request signature is needed when both mutations are allowed");
            });
        }

        [Test]
        public void GuardedInterceptor_IsWrappedOncePerPipelineBuild()
        {
            AssertAsync.Run(async () =>
            {
                var interceptor = new WrappingInterceptor();
                using var client = CreateClient(RespondAsync);
                await client.RegisterPluginAsync(new InterceptorPlugin(interceptor, ReadOnly));
                var wrapsAfterBuild = interceptor.WrapCalls;
                Assert.Greater(wrapsAfterBuild, 0, "the pipeline build wraps the interceptor");

                for (int i = 0; i < 3; i++)
                {
                    using var response = await client.Get("https://example.test/wrap-once").SendBufferedAsync();
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                }

                Assert.AreEqual(wrapsAfterBuild, interceptor.WrapCalls, "a request must not wrap the interceptor again");
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ConcurrentRequests_WithWrappedHandlers_KeepTheirOwnGuard(bool replaceContext)
        {
            AssertAsync.Run(async () =>
            {
                var interceptor = new WrappingInterceptor(replaceContext: replaceContext);
                using var client = CreateClient(RespondWhenDispatched(3));
                await client.RegisterPluginAsync(new InterceptorPlugin(interceptor, ReadOnly));
                var wrapsAfterBuild = interceptor.WrapCalls;

                // The transport answers only once all three dispatches run, so their guards are active together. A
                // call attributed to the wrong guard fails as request replacement or response mutation.
                var responses = await Task.WhenAll(
                    client.Get("https://example.test/a").SendBufferedAsync().AsTask(),
                    client.Get("https://example.test/b").SendBufferedAsync().AsTask(),
                    client.Get("https://example.test/c").SendBufferedAsync().AsTask());

                foreach (var response in responses)
                {
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                    response.Dispose();
                }

                Assert.AreEqual(wrapsAfterBuild, interceptor.WrapCalls);
            });
        }

        [Test]
        public void OverlappingDispatches_OfTheSameContext_KeepTheirOwnGuard()
        {
            AssertAsync.Run(async () =>
            {
                using var client = CreateClient(RespondWhenDispatched(2), new HedgingInterceptor());
                await client.RegisterPluginAsync(new InterceptorPlugin(new WrappingInterceptor(), ReadOnly));

                // Sharing one guard would report a re-dispatch the plugin did not make.
                using var response = await client.Get("https://example.test/hedge").SendBufferedAsync();

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            });
        }

        [Test]
        public void Next_WithNothingFromTheDispatch_IsRejected()
        {
            AssertAsync.Run(async () =>
            {
                using var client = CreateClient(RespondAsync);
                await client.RegisterPluginAsync(new InterceptorPlugin(
                    new WrappingInterceptor(replaceContext: true, replaceRequest: true),
                    PluginCapabilities.MutateRequests));

                await AssertPluginRejectedAsync(
                    () => client.Get("https://example.test/unattributed").SendBufferedAsync(),
                    "belong to no running dispatch");
            });
        }

        [Test]
        public void ReadOnlyPlugin_ForwardingTheBodyOfAnotherRequest_IsRejected()
        {
            AssertAsync.Run(async () =>
            {
                var swap = new BodySwappingInterceptor();
                using var client = CreateClient(RespondAsync);
                await client.RegisterPluginAsync(new InterceptorPlugin(swap, ReadOnly));

                var first = client.Get("https://example.test/first").SendBufferedAsync().AsTask();
                await swap.FirstBodyHeld;

                await AssertPluginRejectedAsync(
                    () => client.Get("https://example.test/second").SendBufferedAsync(),
                    "MutateResponses capability");

                swap.ReleaseFirst();
                using var response = await first;
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, "the first request forwards its own body");
            });
        }

        [Test]
        public void InterceptorReturningNullFromWrap_FailsTheRegistration()
        {
            AssertAsync.Run(async () =>
            {
                using var client = CreateClient(RespondAsync);

                var ex = await TestHelpers.AssertThrowsAsync<PluginException>(async () =>
                    await client.RegisterPluginAsync(new InterceptorPlugin(new NullInterceptor(), ReadOnly)));

                Assert.IsInstanceOf<ArgumentException>(ex.InnerException);
                StringAssert.Contains(nameof(NullInterceptor), ex.InnerException.Message);
            });
        }

        private static async Task AssertPluginRejectedAsync(Func<ValueTask<UHttpResponse>> send, string message)
        {
            var ex = await TestHelpers.AssertThrowsAsync<UHttpException>(async () => (await send()).Dispose());
            Assert.IsInstanceOf<PluginException>(ex.HttpError.InnerException);
            StringAssert.Contains(message, ex.HttpError.InnerException.Message);
        }

        private static UHttpClient CreateClient(DispatchFunc transport, params IHttpInterceptor[] interceptors)
        {
            var options = new UHttpClientOptions { Transport = new DelegateTransport(transport), DisposeTransport = true };
            options.Interceptors.AddRange(interceptors);
            return new UHttpClient(options);
        }

        private static async Task RespondAsync(
            UHttpRequest request, IHttpHandler handler, RequestContext context, CancellationToken cancellationToken)
        {
            handler.OnRequestStart(request, context);
            await handler.OnResponseStartAsync(
                200,
                new HttpHeaders(),
                new MockResponseBodySource(new[] { new ReadOnlyMemory<byte>(new byte[] { 1 }) }, length: 1),
                context);
        }

        private static DispatchFunc RespondWhenDispatched(int count)
        {
            var allDispatched = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var remaining = count;
            return async (request, handler, context, cancellationToken) =>
            {
                if (Interlocked.Decrement(ref remaining) == 0)
                    allDispatched.SetResult(true);
                await allDispatched.Task;
                await RespondAsync(request, handler, context, cancellationToken);
            };
        }

        private sealed class DelegateTransport : IHttpTransport
        {
            private readonly DispatchFunc _dispatch;

            public DelegateTransport(DispatchFunc dispatch) => _dispatch = dispatch;

            public Task DispatchAsync(
                UHttpRequest request, IHttpHandler handler, RequestContext context, CancellationToken cancellationToken = default)
                => _dispatch(request, handler, context, cancellationToken);

            public void Dispose()
            {
            }
        }

        private sealed class InterceptorPlugin : IHttpPlugin
        {
            private readonly IHttpInterceptor _interceptor;

            public InterceptorPlugin(IHttpInterceptor interceptor, PluginCapabilities capabilities)
            {
                _interceptor = interceptor;
                Capabilities = capabilities;
            }

            public string Name => "guard-model";
            public string Version => "1.0.0";
            public PluginCapabilities Capabilities { get; }

            public ValueTask InitializeAsync(PluginContext context, CancellationToken cancellationToken)
            {
                context.RegisterInterceptor(_interceptor);
                return default;
            }

            public ValueTask ShutdownAsync(CancellationToken cancellationToken) => default;
        }

        /// <summary>Always wraps the handler, so the guard cannot recognize the dispatch by its handler.</summary>
        private sealed class WrappingInterceptor : IHttpInterceptor
        {
            private readonly Action<UHttpRequest> _beforeNext;
            private readonly bool _replaceContext;
            private readonly bool _replaceRequest;
            private int _wrapCalls;

            public WrappingInterceptor(
                Action<UHttpRequest> beforeNext = null, bool replaceContext = false, bool replaceRequest = false)
            {
                _beforeNext = beforeNext;
                _replaceContext = replaceContext;
                _replaceRequest = replaceRequest;
            }

            public int WrapCalls => Volatile.Read(ref _wrapCalls);

            public DispatchFunc Wrap(DispatchFunc next)
            {
                Interlocked.Increment(ref _wrapCalls);
                return async (request, handler, context, cancellationToken) =>
                {
                    _beforeNext?.Invoke(request);
                    var nextRequest = _replaceRequest ? request.Clone() : request;
                    var nextContext = _replaceContext ? new RequestContext(nextRequest) : context;
                    await next(nextRequest, new ForwardingHandler(handler), nextContext, cancellationToken);
                };
            }
        }

        /// <summary>Runs two dispatches of the same request and context at once and discards the first response.</summary>
        private sealed class HedgingInterceptor : IHttpInterceptor
        {
            public DispatchFunc Wrap(DispatchFunc next)
            {
                return (request, handler, context, cancellationToken) => Task.WhenAll(
                    next(request, new DiscardingHandler(), context, cancellationToken),
                    next(request, handler, context, cancellationToken));
            }
        }

        private sealed class BodySwappingInterceptor : IHttpInterceptor
        {
            private readonly TaskCompletionSource<bool> _held =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> _release =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private IResponseBodySource _firstBody;

            public Task FirstBodyHeld => _held.Task;

            public void ReleaseFirst() => _release.SetResult(true);

            public DispatchFunc Wrap(DispatchFunc next)
            {
                return (request, handler, context, cancellationToken) =>
                    next(request, new ForwardingHandler(handler, SelectBodyAsync), context, cancellationToken);
            }

            private async ValueTask<IResponseBodySource> SelectBodyAsync(IResponseBodySource body)
            {
                if (_firstBody != null)
                    return _firstBody;

                _firstBody = body;
                _held.SetResult(true);
                await _release.Task;
                return body;
            }
        }

        private sealed class NullInterceptor : IHttpInterceptor
        {
            public DispatchFunc Wrap(DispatchFunc next) => null;
        }

        private sealed class ForwardingHandler : IHttpHandler
        {
            private readonly IHttpHandler _inner;
            private readonly Func<IResponseBodySource, ValueTask<IResponseBodySource>> _selectBody;

            public ForwardingHandler(
                IHttpHandler inner, Func<IResponseBodySource, ValueTask<IResponseBodySource>> selectBody = null)
            {
                _inner = inner;
                _selectBody = selectBody;
            }

            public void OnRequestStart(UHttpRequest request, RequestContext context) => _inner.OnRequestStart(request, context);

            public async ValueTask OnResponseStartAsync(
                int statusCode, HttpHeaders headers, IResponseBodySource body, RequestContext context)
            {
                var forwarded = _selectBody != null ? await _selectBody(body) : body;
                await _inner.OnResponseStartAsync(statusCode, headers, forwarded, context);
            }

            public void OnResponseError(UHttpException error, RequestContext context) => _inner.OnResponseError(error, context);
        }

        private sealed class DiscardingHandler : IHttpHandler
        {
            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(
                int statusCode, HttpHeaders headers, IResponseBodySource body, RequestContext context) => body.DisposeAsync();

            public void OnResponseError(UHttpException error, RequestContext context)
            {
            }
        }

        private sealed class HashCountingValue
        {
            private int _hashCalls;

            public int HashCalls => Volatile.Read(ref _hashCalls);

            public override int GetHashCode()
            {
                Interlocked.Increment(ref _hashCalls);
                return 1;
            }

            public override bool Equals(object obj) => ReferenceEquals(this, obj);
        }

        private sealed class CountingMemoryManager : MemoryManager<byte>
        {
            private readonly byte[] _bytes;
            private int _spanReads;

            public CountingMemoryManager(byte[] bytes) => _bytes = bytes;

            public int SpanReads => Volatile.Read(ref _spanReads);

            // The base property asks for the span to learn the length; only reads of the content count here.
            public override Memory<byte> Memory => CreateMemory(_bytes.Length);

            public override Span<byte> GetSpan()
            {
                Interlocked.Increment(ref _spanReads);
                return _bytes;
            }

            public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();

            public override void Unpin()
            {
            }

            protected override void Dispose(bool disposing)
            {
            }
        }
    }
}
