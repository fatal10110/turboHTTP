#if NETCOREAPP
using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http1;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// What the token sources of one HTTP/1.1 exchange allocate (#642, #674), exact on .NET. Every stream here
    /// answers synchronously, so the whole section runs on the measured thread.
    /// </summary>
    [TestFixture]
    public sealed class RequestTokenSourceAllocationTests
    {
        private static readonly StreamingOptions Options = new StreamingOptions();
        private static readonly TimeSpan NeverFires = TimeSpan.FromMinutes(10);

        // What the armed watchdog allocates beyond its token source: 72 bytes on .NET 8 (the abort callback's
        // state among them). With a source for the timer and another linked to it and the caller it was 144.
        private const long BeyondOneSourceBytes = 96;

        [Test]
        public void BufferedBodyRead_CancellableCallerToken_AllocatesWhatAnUncancellableOneDoes()
        {
            using var caller = new CancellationTokenSource();
            using var request = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
            var destination = new byte[4];

            long none = ThreadAllocations.PerRun(
                () => ReadBody(destination, request.Token, caller.Token, CancellationToken.None));
            long linked = ThreadAllocations.PerRun(
                () => ReadBody(destination, request.Token, caller.Token, caller.Token));

            TestContext.WriteLine("[#642][Allocation] body_read token=none bytes=" + none + " token=caller bytes=" + linked);
            Assert.AreEqual(none, linked, "bytes the caller's token adds to a buffered body read");
        }

        [Test]
        public void FirstByteWatchdog_AllocatesOneTokenSource()
        {
            using var caller = new CancellationTokenSource();
            long unarmed = ThreadAllocations.PerRun(() => Exchange(caller.Token, default));
            long armed = ThreadAllocations.PerRun(() => Exchange(caller.Token, NeverFires));
            long stateMachines = StateMachineBytes(typeof(Http11Exchange), "AwaitFirstResponseByteAsync") +
                StateMachineBytes(typeof(BufferedStreamReader), nameof(BufferedStreamReader.EnsureBufferedAsync));
            long watchdog = armed - unarmed - stateMachines;
            long oneSource = ThreadAllocations.PerRun(() => WatchdogSource(caller.Token));

            TestContext.WriteLine("[#674][Allocation] exchange unarmed bytes=" + unarmed + " armed bytes=" + armed +
                " state machines=" + stateMachines + " watchdog=" + watchdog + " one source=" + oneSource);
            Assert.LessOrEqual(watchdog, oneSource + BeyondOneSourceBytes, "bytes the armed watchdog adds");
        }

        // The runtime's part of the watchdog: one linked source with a timer and one registration.
        private static void WatchdogSource(CancellationToken caller)
        {
            using var source = CancellationTokenSource.CreateLinkedTokenSource(caller);
            source.CancelAfter(NeverFires);
            using var registration = source.Token.Register(static _ => { }, null);
        }

        // An async method's state machine is an object only in code compiled without optimization (this harness).
        private static long StateMachineBytes(Type owner, string method)
        {
            var type = owner
                .GetMethod(method, BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .GetCustomAttribute<AsyncStateMachineAttribute>()
                .StateMachineType;
            return type.IsValueType ? 0 : ThreadAllocations.PerRun(() => RuntimeHelpers.GetUninitializedObject(type));
        }

        private static void ReadBody(
            byte[] destination, CancellationToken requestToken, CancellationToken linkedCallerToken, CancellationToken readToken)
        {
            var reader = new BufferedStreamReader(new AbandonedReadStream("abcd"));
            reader.BeginBody();
            using var head = new ParsedResponseHead(reader)
            {
                StatusCode = 200,
                Headers = HttpHeaders.Empty,
                BodyKind = Http11ResponseBodyKind.ContentLength,
                ContentLength = 4
            };
            var source = new Http11ResponseBodySource(
                head, null, null, requestToken, NeverFires, Options, linkedCallerToken: linkedCallerToken);
            var read = source.ReadAsync(destination, readToken);
            // Not an Assert: a constraint allocates.
            if (!read.IsCompletedSuccessfully || read.Result != 4)
                throw new InvalidOperationException("The body read must complete synchronously.");
            source.Abort();
        }

        private static void Exchange(CancellationToken caller, TimeSpan firstByteTimeout)
        {
            using var stream = new Http11ExchangeTests.ScriptedDuplexStream();
            stream.Enqueue("HTTP/1.1 204 No Content\r\n\r\n");
            using var request = new UHttpRequest(HttpMethod.GET, new Uri("http://example.test/"));
            var exchange = Http11Exchange.SendAsync(
                stream,
                new BufferedStreamReader(stream),
                request,
                new Http11ExchangeOptions(Options, firstByteTimeout),
                null,
                new Http11RequestWriteState(),
                caller);
            if (exchange.Status != TaskStatus.RanToCompletion)
                throw new InvalidOperationException("The exchange must complete synchronously.");
            exchange.Result.Dispose();
        }
    }
}
#endif
