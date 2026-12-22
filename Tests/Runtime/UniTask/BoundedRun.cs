using System;
using System.Threading.Tasks;

namespace TurboHTTP.Tests.UniTaskAdapter
{
    /// <summary>
    /// The bounded wait of <c>AssertAsync.Run</c> for this assembly, which does not reference
    /// TurboHTTP.Tests.Runtime (#896): the body runs on the thread pool, and one that never completes
    /// fails its test instead of blocking the calling (Unity main) thread forever.
    /// </summary>
    internal static class BoundedRun
    {
        // AssertAsync.DefaultBound.
        private static readonly TimeSpan Bound = TimeSpan.FromMinutes(5);

        internal static void Run(Func<Task> body)
        {
            var task = Task.Run(body);
            if (!((IAsyncResult)task).AsyncWaitHandle.WaitOne(Bound))
                throw new TimeoutException("The asynchronous test body did not complete within " + Bound.TotalSeconds + " s.");

            task.GetAwaiter().GetResult(); // blocking-ok: completed within the bound above
        }
    }
}
