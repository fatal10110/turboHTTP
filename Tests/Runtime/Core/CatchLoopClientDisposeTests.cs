using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// The loops of <see cref="UHttpClient"/> that #1324 is about, driven for real: every interceptor is disposed
    /// once, last to first, and then the transport, whichever of them throw.
    /// </summary>
    [TestFixture]
    public sealed class CatchLoopClientDisposeTests
    {
        [Test]
        public void Dispose([Values("....", ".X", ".X..", "XX.X", "XXXX")] string items)
        {
            var trace = new CatchLoopTrace(items);
            var client = new UHttpClient(CreateOptions(trace));

            trace.Run(client.Dispose);

            trace.AssertVisited(trace.LastToFirst + " transport");
        }

        // The same loop from its other caller.
        [Test]
        public void RejectedConstructor([Values("....", ".X", ".X..", "XX.X", "XXXX")] string items)
        {
            var trace = new CatchLoopTrace(items);
            var options = CreateOptions(trace);
            options.BaseUrl = "ftp://example.test/";

            trace.Run(() =>
            {
                // A loop that reads a wrong index replaces the rejection with an ArgumentOutOfRangeException.
                var failure = Assert.Catch(() => new UHttpClient(options));
                if (failure.GetType() != typeof(ArgumentException))
                    ExceptionDispatchInfo.Capture(failure).Throw();
            });

            trace.AssertVisited(trace.LastToFirst + " transport");
        }

        // The async twin keeps its index in the state machine. No failure of it was reported.
        [Test]
        public void DisposeAsync([Values("....", ".X", ".X..", "XX.X", "XXXX")] string items)
        {
            var trace = new CatchLoopTrace(items);
            var client = new UHttpClient(CreateOptions(trace));

            trace.Run(() => AssertAsync.Run(async () => await client.DisposeAsync()));

            trace.AssertVisited(trace.LastToFirst + " transport");
        }

        private static UHttpClientOptions CreateOptions(CatchLoopTrace trace)
        {
            var options = new UHttpClientOptions
            {
                Transport = new TracedTransport(trace),
                DisposeTransport = true,
                DisposeInterceptors = true,
                FollowRedirects = false
            };
            for (int i = 0; i < trace.Count; i++)
                options.Interceptors.Add(new TracedInterceptor(trace, i));
            return options;
        }

        private sealed class TracedInterceptor : IHttpInterceptor, IDisposable
        {
            private readonly CatchLoopTrace _trace;
            private readonly int _index;

            public TracedInterceptor(CatchLoopTrace trace, int index)
            {
                _trace = trace;
                _index = index;
            }

            public DispatchFunc Wrap(DispatchFunc next) => next;

            public void Dispose() => _trace.Visit(_index);
        }

        private sealed class TracedTransport : IHttpTransport
        {
            private readonly CatchLoopTrace _trace;

            public TracedTransport(CatchLoopTrace trace)
            {
                _trace = trace;
            }

            public Task DispatchAsync(
                UHttpRequest request,
                IHttpHandler handler,
                RequestContext context,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException("The client is only disposed.");
            }

            public void Dispose() => _trace.Record("transport");
        }
    }
}
