using System;
using System.Linq;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Observability;

namespace TurboHTTP.Tests.Observability
{
    /// <summary>
    /// The monitor's loops that go on after a caught exception (#1324): every subscriber is raised and every header
    /// is copied once, in order, whichever of the callbacks throw.
    /// </summary>
    [TestFixture]
    public sealed class CatchLoopMonitorTests
    {
        [Test]
        public void PublishEvent([Values("....", ".X", "X...", ".X..", "XX.X", "XXXX")] string items)
        {
            var trace = new CatchLoopTrace(items);
            var store = new MonitorCaptureStore { DiagnosticLogger = _ => { } };
            for (int i = 0; i < trace.Count; i++)
            {
                int index = i;
                store.OnRequestCaptured += _ => trace.Visit(index);
            }

            trace.Run(store.ClearHistory);

            trace.AssertVisited(trace.FirstToLast);
        }

        [Test]
        public void CopyHeaders([Values("....", ".X", "X...", ".X..", "XX.X", "XXXX")] string items)
        {
            var trace = new CatchLoopTrace(items);
            var store = new MonitorCaptureStore
            {
                DiagnosticLogger = _ => { },
                HeaderValueTransform = (name, value) =>
                {
                    trace.Visit(int.Parse(value));
                    return "seen";
                }
            };
            using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/"));
            for (int i = 0; i < trace.Count; i++)
                request.WithHeader("X-Item-" + i, i.ToString());

            MonitorEventBuilder.RequestCapture capture = null;
            trace.Run(() => capture = MonitorEventBuilder.BuildRequestCapture(store, request));

            trace.AssertVisited(trace.FirstToLast);
            Assert.AreEqual(
                string.Join(" ", Enumerable.Range(0, trace.Count).Select(i => trace.Throws(i) ? i.ToString() : "seen")),
                string.Join(" ", Enumerable.Range(0, trace.Count).Select(i => capture.Headers["X-Item-" + i])),
                "a header whose transform threw keeps its value");
        }
    }
}
