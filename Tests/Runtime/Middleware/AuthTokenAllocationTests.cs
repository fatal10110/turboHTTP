#if NETCOREAPP
using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Auth;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// Allocation gate for #756: once warm, looking up an unchanged token and attaching it allocates nothing. The
    /// harness runs a debug build, where the compiler makes the state machine of each async method an object; those
    /// objects do not exist in an optimized build and are counted apart.
    /// </summary>
    [TestFixture]
    public sealed class AuthTokenAllocationTests
    {
        private const string Key = "user-1";
        private static readonly Uri Target = new Uri("https://a.test/start");
        private static readonly DateTime Now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        [TestCase("static")]
        [TestCase("oauth")]
        public void TokenLookup_AllocatesNothing(string kind)
        {
            var provider = CreateProvider(kind);

            var bytes = ThreadAllocations.PerRun(() => RequireCompleted(provider.GetTokenAsync(CancellationToken.None)));

            var stateMachines = LookupStateMachines(kind);
            TestContext.WriteLine($"{kind} token lookup: {bytes} B, of which debug state machines {stateMachines} B");
            Assert.AreEqual(0, bytes - stateMachines);
        }

        // The request copy, the context and its state belong to a send, not to the token. A request handed over
        // by the interceptor before and a context that is already warm leave only what auth itself allocates.
        [TestCase("static")]
        [TestCase("oauth")]
        public void Interceptor_OnAHandedOverRequest_AllocatesNothing(string kind)
        {
            var auth = new AuthInterceptor(
                CreateProvider(kind), new AuthInterceptorOptions { OverrideExistingAuthorization = true });
            var dispatch = auth.Wrap((request, handler, context, cancellationToken) => Task.CompletedTask);
            using var request = new UHttpRequest(HttpMethod.GET, Target);
            var context = new RequestContext(request);
            var handler = new SilentHandler();

            var bytes = ThreadAllocations.PerRun(() =>
            {
                request.HandOffTo(dispatch);
                RequireCompleted(dispatch(request, handler, context, CancellationToken.None));
            });

            var stateMachines = LookupStateMachines(kind) + StateMachineBytes(dispatch.Method) +
                StateMachineBytes(typeof(AuthInterceptor), "GetProviderTokenAsync") +
                StateMachineBytes(typeof(AuthInterceptor), "DispatchWithTokenAsync");
            TestContext.WriteLine($"{kind} token, interceptor: {bytes} B, of which debug state machines {stateMachines} B");
            Assert.AreEqual("Bearer token-1", request.Headers.Get("Authorization"));
            Assert.AreEqual(0, bytes - stateMachines);
        }

        /// <summary>The numbers of the PR: a whole send with its own context and request copy.</summary>
        [Test]
        public void WholeSend_CostsTheSameForAStaticAndAnOAuthToken()
        {
            var withStatic = BytesPerSend(CreateProvider("static"));
            var withOAuth = BytesPerSend(CreateProvider("oauth"));
            TestContext.WriteLine($"whole send: static {withStatic} B, oauth {withOAuth} B");

            Assert.AreEqual(withStatic, withOAuth - LookupStateMachines("oauth"));
        }

        private static long LookupStateMachines(string kind)
        {
            return kind == "oauth" ? StateMachineBytes(typeof(OAuthClient), "GetValidTokenCoreAsync") : 0;
        }

        private static long StateMachineBytes(Type type, string method)
        {
            return StateMachineBytes(type.GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic));
        }

        // Zero for the struct an optimized build makes.
        private static long StateMachineBytes(MethodInfo method)
        {
            var type = method.GetCustomAttribute<AsyncStateMachineAttribute>().StateMachineType;
            return type.IsValueType
                ? 0
                : ThreadAllocations.PerRun(() => GC.KeepAlive(RuntimeHelpers.GetUninitializedObject(type)));
        }

        private static long BytesPerSend(IAuthTokenProvider provider)
        {
            var dispatch = new AuthInterceptor(provider)
                .Wrap((request, handler, context, cancellationToken) => Task.CompletedTask);
            using var request = new UHttpRequest(HttpMethod.GET, Target);
            var handler = new SilentHandler();
            return ThreadAllocations.PerRun(() =>
                RequireCompleted(dispatch(request, handler, new RequestContext(request), CancellationToken.None)));
        }

        private static IAuthTokenProvider CreateProvider(string kind)
        {
            if (kind == "static")
                return new StaticTokenProvider("token-1");

            var store = new InMemoryTokenStore();
            RequireCompleted(store.SetAsync(
                Key, new OAuthToken("token-1", Now.AddHours(1), "refresh-1"), CancellationToken.None));
            var client = new UHttpClient(new UHttpClientOptions
            {
                Transport = new MockTransport(),
                DisposeTransport = true
            });
            var template = new OAuthRefreshRequest
            {
                Config = new OAuthConfig { ClientId = "client", TokenEndpoint = new Uri("https://auth.test/token") }
            };
            return new OAuthTokenProvider(new OAuthClient(client, store, utcNow: () => Now), Key, template);
        }

        private static void RequireCompleted(Task task)
        {
            if (task.Status != TaskStatus.RanToCompletion)
                throw new InvalidOperationException("the call must complete synchronously to be measured");
        }

        private sealed class SilentHandler : IHttpHandler
        {
            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(int statusCode, HttpHeaders headers, IResponseBodySource body, RequestContext context)
            {
                return default;
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
            }
        }
    }
}
#endif
