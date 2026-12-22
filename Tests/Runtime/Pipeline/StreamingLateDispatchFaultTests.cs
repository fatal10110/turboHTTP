using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Tests.Transport;

namespace TurboHTTP.Tests.Pipeline
{
    /// <summary>
    /// #560: a dispatch that faults after its streaming response was delivered cannot change the response,
    /// and its exception is observed, as it always was for a buffered send.
    /// </summary>
    [TestFixture]
    public class StreamingLateDispatchFaultTests
    {
        [Test]
        public void LateDispatchFault_KeepsDeliveredResponse_AndIsObserved()
        {
            using var probe = new UnobservedTaskProbe();
            var marker = new InvalidOperationException("late dispatch fault");

            Assert.AreEqual(TaskStatus.RanToCompletion, DeliverThenFault(marker));
            probe.CollectWithControl();

            if (!probe.ControlReported)
            {
                TestRequirements.IgnoreEnvironment("This runtime did not report a known unobserved faulted task.");
                return;
            }

            Assert.IsFalse(probe.WasReported(marker), "nobody observed the late dispatch fault");
        }

        // Not inlined, so the dispatch task is unreachable once this returns.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static TaskStatus DeliverThenFault(Exception marker)
        {
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/late-fault"));
            var dispatch = new TaskCompletionSource<bool>();
            var responseTask = StreamingDispatchBridge.CollectResponseAsync(
                (req, handler, ctx, ct) =>
                {
                    handler.OnRequestStart(req, ctx);
                    var delivered = handler.OnResponseStartAsync(
                        200, new HttpHeaders(), new BufferedResponseBodySource(new byte[] { 1 }), ctx);
                    Assert.IsTrue(delivered.IsCompletedSuccessfully);
                    return dispatch.Task;
                },
                request,
                new RequestContext(request),
                CancellationToken.None);

            Assert.AreEqual(TaskStatus.RanToCompletion, responseTask.Status);

            // The bridge's continuation runs inside this call (ExecuteSynchronously).
            dispatch.SetException(marker);

            var status = responseTask.Status;
            responseTask.GetAwaiter().GetResult().Dispose();
            return status;
        }
    }
}
