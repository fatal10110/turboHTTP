#if NETCOREAPP
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Middleware;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// Allocation gates of redirect following: a request that is not redirected pays for one handler object (#794),
    /// and a followed hop copies the headers and the metadata once and the body never (#805). The harness runs a
    /// debug build, where the compiler makes the state machine of each async method an object; those objects do
    /// not exist in an optimized build when the method completes synchronously, and are counted apart.
    /// </summary>
    [TestFixture]
    public sealed class RedirectAllocationTests
    {
        private static readonly Uri Start = new Uri("https://a.test/start");

        [Test]
        public void NotRedirected_AllocatesOnlyTheHandler()
        {
            var dispatch = new RedirectInterceptor().Wrap(
                (request, handler, context, cancellationToken) =>
                    handler.OnResponseStartAsync(200, HttpHeaders.Empty, null, context).AsTask());
            using var request = new UHttpRequest(HttpMethod.GET, Start);
            var context = new RequestContext(request);
            var inner = new SilentHandler();

            var bytes = ThreadAllocations.PerRun(
                () => RequireCompleted(dispatch(request, inner, context, CancellationToken.None)));

            var stateMachines = StateMachineBytes(dispatch.Method) +
                StateMachineBytes(typeof(RedirectHandler).GetMethod(nameof(RedirectHandler.OnResponseStartAsync)));
            var redirectHandler = ObjectBytes(typeof(RedirectHandler));
            TestContext.WriteLine(
                $"not redirected: {bytes - stateMachines} B (handler {redirectHandler} B), plus debug state machines {stateMachines} B");
            Assert.AreEqual(redirectHandler, bytes - stateMachines);
        }

        [Test]
        public void BodyPreservingChain_AllocatesNoBodySizedArray()
        {
            const int BodyBytes = 1024 * 1024;
            var dispatch = new RedirectInterceptor().Wrap((request, handler, context, cancellationToken) =>
            {
                switch (request.Uri.AbsolutePath)
                {
                    case "/start":
                        return Respond(handler, context, 307, "/second");
                    case "/second":
                        return Respond(handler, context, 308, "/third");
                    default:
                        return handler.OnResponseStartAsync(200, HttpHeaders.Empty, null, context).AsTask();
                }
            });
            using var request = new UHttpRequest(HttpMethod.POST, Start, body: new byte[BodyBytes]);
            var inner = new SilentHandler();

            var bytes = ThreadAllocations.PerRun(() => RequireCompleted(
                dispatch(request, inner, new RequestContext(request), CancellationToken.None)));

            TestContext.WriteLine($"307 then 308 with a {BodyBytes} B body: {bytes} B");
            Assert.Less(bytes, BodyBytes / 16);
        }

        [Test]
        public void Hop_CopiesHeadersAndMetadataOnce()
        {
            var metadata = new Dictionary<string, object>();
            using var request = new UHttpRequest(HttpMethod.GET, Start);
            for (int i = 0; i < 32; i++)
            {
                var number = i.ToString(CultureInfo.InvariantCulture);
                request.WithHeader("X-Header-" + number, "value");
                metadata["key-" + number] = "value";
            }

            request.WithMetadata(metadata);
            var target = new Uri("https://a.test/next");

            var headersCopy = ThreadAllocations.PerRun(
                () => GC.KeepAlive(HttpHeaders.CreateRequestFields(request.Headers)));
            var metadataCopy = ThreadAllocations.PerRun(
                () => GC.KeepAlive(new Dictionary<string, object>(metadata)));
            var hop = ThreadAllocations.PerRun(() => GC.KeepAlive(
                RedirectInterceptor.BuildRedirectRequest(request, target, HttpStatusCode.Found, crossOrigin: false)));

            TestContext.WriteLine($"hop: {hop} B (one headers copy {headersCopy} B, one metadata copy {metadataCopy} B)");
            Assert.Less(hop, headersCopy + metadataCopy + (Math.Min(headersCopy, metadataCopy) / 2));
        }

        private static Task Respond(IHttpHandler handler, RequestContext context, int status, string location)
        {
            var headers = new HttpHeaders();
            headers.Set("Location", location);
            return handler.OnResponseStartAsync(status, headers, null, context).AsTask();
        }

        // Zero for the struct an optimized build makes.
        private static long StateMachineBytes(MethodInfo method)
        {
            var type = method.GetCustomAttribute<AsyncStateMachineAttribute>().StateMachineType;
            return type.IsValueType ? 0 : ObjectBytes(type);
        }

        private static long ObjectBytes(Type type)
        {
            return ThreadAllocations.PerRun(() => GC.KeepAlive(RuntimeHelpers.GetUninitializedObject(type)));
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
