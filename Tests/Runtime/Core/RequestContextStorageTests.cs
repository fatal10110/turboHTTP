using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Observability;
using TurboHTTP.Testing;
using TurboHTTP.Transport.Http1;
#if NETCOREAPP
using System.Runtime.CompilerServices;
#endif

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// The timeline and state of a <see cref="RequestContext"/> (#553): a request nobody observes allocates only the
    /// context object, a reader still sees every event and value, and recycled storage never leaks into another
    /// context.
    /// </summary>
    [TestFixture]
    public sealed class RequestContextStorageTests
    {
        private static readonly UHttpRequest Request =
            new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/context"));

        [Test]
        public void EmptySnapshots_AreShared()
        {
            var first = new RequestContext(Request);
            var second = new RequestContext(Request);
            var empty = first.State;

            Assert.AreEqual(0, empty.Count);
            Assert.AreSame(empty, second.State);
            Assert.AreEqual(0, first.Timeline.Count);

            first.SetState("key", 1);
            first.RecordEvent("event");
            first.Clear();

            Assert.AreSame(empty, first.State);
            Assert.AreEqual(0, first.Timeline.Count);
            Assert.AreEqual(7, first.GetState("key", 7));
        }

        [Test]
        public void Timeline_IsAnOrderedSnapshot_ThatKeepsItsEventsAcrossReads()
        {
            var context = new RequestContext(Request);
            var data = new Dictionary<string, object> { ["n"] = 1 };
            context.RecordEvent("first", data);
            context.RecordEvent("second");

            var before = context.Timeline;
            Assert.AreSame(before, context.Timeline);

            for (var i = 0; i < 100; i++)
                context.RecordEvent("more" + i);
            var after = context.Timeline;

            Assert.AreEqual(2, before.Count);
            Assert.AreEqual(102, after.Count);
            Assert.AreSame(before[0], after[0]);
            Assert.AreSame(before[1], after[1]);
            Assert.AreEqual("first", after[0].Name);
            Assert.AreSame(data, after[0].Data);
            Assert.IsNull(after[1].Data);
            for (var i = 0; i < 100; i++)
                Assert.AreEqual("more" + i, after[i + 2].Name);
        }

        [Test]
        public void Snapshots_SurviveClear_AndTheReuseOfTheStorage()
        {
            var context = new RequestContext(Request);
            context.RecordEvent("mine");
            context.SetState("key", "mine");
            var timeline = context.Timeline;
            var state = context.State;

            context.Clear();
            var next = new RequestContext(Request);
            next.RecordEvent("theirs");
            next.SetState("key", "theirs");

            Assert.AreEqual("mine", timeline.Single().Name);
            Assert.AreEqual("mine", state["key"]);
            Assert.AreEqual("theirs", next.Timeline.Single().Name);
            Assert.AreEqual("theirs", next.State["key"]);

            // A late writer of the cleared context gets storage of its own.
            context.RecordEvent("late");
            Assert.AreEqual("late", context.Timeline.Single().Name);
            Assert.AreEqual(0, context.State.Count);
            Assert.AreEqual("theirs", next.Timeline.Single().Name);
        }

        [Test]
        public void AVeryLargeContext_LeavesReusableStorageBehind()
        {
            var context = new RequestContext(Request);
            for (var round = 0; round < 3; round++)
            {
                for (var i = 0; i < 200; i++)
                {
                    context.RecordEvent("event" + i);
                    context.SetState("key" + i, i);
                }

                Assert.AreEqual(200, context.Timeline.Count);
                Assert.AreEqual(200, context.State.Count);
                Assert.AreEqual(199, context.GetState("key199", -1));

                context.Clear();
                Assert.AreEqual(0, context.Timeline.Count);
                Assert.AreEqual(0, context.State.Count);
                Assert.AreEqual(-1, context.GetState("key199", -1));
            }
        }

        [Test]
        public void State_IsASnapshot_AndBoolsShareTheirBoxes()
        {
            var context = new RequestContext(Request);
            context.SetState("on", true);
            context.SetState("off", false);
            var before = context.State;
            context.SetState("on2", true);
            context.SetState("off2", false);
            var after = context.State;

            Assert.AreEqual(2, before.Count);
            Assert.AreEqual(4, after.Count);
            Assert.AreEqual(true, after["on"]);
            Assert.AreEqual(false, after["off"]);
            Assert.AreSame(after["on"], after["on2"]);
            Assert.AreSame(after["off"], after["off2"]);
            Assert.IsTrue(context.GetState("on", false));
            Assert.IsFalse(context.GetState("off", true));
            Assert.AreEqual("other", context.GetState("on", "other"));
        }

        [Test]
        public void RequestBodyBytesSent_StaysALong_AndZeroSharesItsBox()
        {
            const string Key = TransportBehaviorFlags.RequestBodyBytesSent;
            var first = new RequestContext(Request);
            var second = new RequestContext(Request);
            // An exchange without a body, as the HTTP/1.1 transport reports it.
            Http11Exchange.RecordRequestBodyBytesSent(first, new Http11RequestWriteState());
            Http11Exchange.RecordRequestBodyBytesSent(second, new Http11RequestWriteState());

            Assert.IsInstanceOf<long>(first.State[Key]);
            Assert.AreEqual(0L, first.State[Key]);
            Assert.AreEqual(0L, first.GetState(Key, -1L));
            Assert.AreSame(first.State[Key], second.State[Key]);

            first.SetRequestBodyBytesSent(7);
            Assert.IsInstanceOf<long>(first.State[Key]);
            Assert.AreEqual(7L, first.GetState(Key, -1L));
            Assert.AreEqual(0L, second.GetState(Key, -1L));
        }

        [Test]
        public void NullKey_IsRejected_WithAndWithoutStoredState()
        {
            var context = new RequestContext(Request);
            Assert.Throws<ArgumentNullException>(() => context.GetState<int>(null));
            Assert.Throws<ArgumentNullException>(() => context.SetState(null, "value"));
            context.SetState("key", "value");
            Assert.Throws<ArgumentNullException>(() => context.GetState<int>(null));
            Assert.AreEqual("value", context.GetState<string>("key"));
        }

        [Test]
        public void ConcurrentWritesReadsAndClears_NeverMixContexts()
        {
            const int Workers = 4;
            const int Rounds = 2000;
            var failures = new ConcurrentQueue<string>();
            // Two workers share each context, so a write or read races the other worker's Clear and the reuse of the
            // storage by the other pair.
            var contexts = new[] { new RequestContext(Request), new RequestContext(Request) };
            var names = new[] { "a", "b" };
            using var barrier = new Barrier(Workers);
            var threads = new Thread[Workers];
            for (var t = 0; t < Workers; t++)
            {
                var own = t % 2;
                threads[t] = new Thread(() =>
                {
                    try
                    {
                        if (!barrier.SignalAndWait(TimeSpan.FromSeconds(30)))
                            throw new TimeoutException("the workers did not start together");
                        for (var r = 0; r < Rounds; r++)
                        {
                            var context = contexts[own];
                            context.RecordEvent(names[own]);
                            context.SetState("owner", names[own]);
                            foreach (var evt in context.Timeline)
                            {
                                if (evt.Name != names[own])
                                    failures.Enqueue($"{names[own]} read an event of {evt.Name}");
                            }

                            var owner = context.GetState("owner", names[own]);
                            if (owner != names[own])
                                failures.Enqueue($"{names[own]} read the state of {owner}");
                            if (r % 3 == 0)
                                context.Clear();
                        }
                    }
                    catch (Exception ex)
                    {
                        failures.Enqueue(ex.ToString());
                    }
                });
            }

            foreach (var thread in threads)
                thread.Start();
            foreach (var thread in threads)
                Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(60)), "a worker did not finish");

            Assert.IsTrue(failures.IsEmpty, string.Join(Environment.NewLine, failures.Take(5)));
        }

        [Test]
        public void Monitor_ReceivesTheTimelineOfAClientSend()
        {
            AssertAsync.Run(async () =>
            {
                var captureEnabled = MonitorInterceptor.CaptureEnabled;
                var captureWithoutViewer = MonitorInterceptor.CaptureWithoutViewer;
                MonitorInterceptor.ClearHistory();
                MonitorInterceptor.CaptureEnabled = true;
                MonitorInterceptor.CaptureWithoutViewer = true;
                try
                {
                    var options = new UHttpClientOptions
                    {
                        Transport = new MockTransport(),
                        Interceptors = new List<IHttpInterceptor> { new MonitorInterceptor(), new EventInterceptor() }
                    };
                    using var client = new UHttpClient(options);
                    using var response = await client.Get("https://example.test/monitored").SendBufferedAsync();

                    var history = new List<HttpMonitorEvent>();
                    MonitorInterceptor.GetHistorySnapshot(history);
                    var timeline = history.Single().Timeline;
                    Assert.AreEqual("RequestStart", timeline[0].Name);
                    var custom = timeline.Single(evt => evt.Name == "Custom");
                    Assert.AreEqual("1", custom.Data["attempt"]);
                    Assert.GreaterOrEqual(custom.Timestamp, timeline[0].Timestamp);
                }
                finally
                {
                    MonitorInterceptor.CaptureEnabled = captureEnabled;
                    MonitorInterceptor.CaptureWithoutViewer = captureWithoutViewer;
                    MonitorInterceptor.ClearHistory();
                }
            });
        }

#if NETCOREAPP
        [Test]
        public void UnobservedRequest_AllocatesOnlyTheContextObject()
        {
            var writeState = new Http11RequestWriteState();

            // The writes of a plain HTTP/1.1 GET, plus enough events to cover a retried one.
            void Send()
            {
                var context = new RequestContext(Request);
                context.RecordEvent("RequestStart");
                context.SetState(TransportBehaviorFlags.StreamingResponseRequested, false);
                context.SetState(TransportBehaviorFlags.SelfDrainsResponseBody, true);
                for (var i = 0; i < 10; i++)
                    context.RecordEvent("Transport");
                Http11Exchange.RecordRequestBodyBytesSent(context, writeState);
                if (!context.GetState(TransportBehaviorFlags.SelfDrainsResponseBody, false))
                    throw new AssertionException("The flag was not stored.");
                context.Stop();
                context.Clear();
            }

            var bytes = ThreadAllocations.PerRun(Send);
            var contextObject = ThreadAllocations.PerRun(
                () => GC.KeepAlive(RuntimeHelpers.GetUninitializedObject(typeof(RequestContext))));

            TestContext.Out.WriteLine(
                "request_context_unobserved managed_bytes=" + bytes + " context_object_bytes=" + contextObject);
            Assert.AreEqual(contextObject, bytes);
        }
#endif

        private sealed class EventInterceptor : IHttpInterceptor
        {
            public DispatchFunc Wrap(DispatchFunc next)
            {
                return (request, handler, context, cancellationToken) =>
                {
                    context.RecordEvent("Custom", new Dictionary<string, object> { ["attempt"] = 1 });
                    return next(request, handler, context, cancellationToken);
                };
            }
        }
    }
}
