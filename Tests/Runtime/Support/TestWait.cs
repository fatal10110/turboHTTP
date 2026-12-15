using System;
using System.Diagnostics;
using System.Threading.Tasks;
using NUnit.Framework;

namespace TurboHTTP.Tests
{
    /// <summary>
    /// Bounded polling for state that another thread sets asynchronously and that has no event or completion
    /// source to await (#895, #1307). The bound fails the test with <c>message</c>; it never decides a pass,
    /// so a slow host only makes the wait longer.
    /// </summary>
    internal static class TestWait
    {
        public const int DefaultTimeoutMs = 5000;

        /// <summary>Polls <paramref name="condition"/> until it holds; fails the test after <paramref name="timeoutMs"/>.</summary>
        public static async Task UntilAsync(Func<bool> condition, string message, int timeoutMs = DefaultTimeoutMs)
        {
            if (condition == null) throw new ArgumentNullException(nameof(condition));

            var elapsed = Stopwatch.StartNew();
            while (!condition())
            {
                if (elapsed.ElapsedMilliseconds > timeoutMs)
                    Assert.Fail(message + " (not reached within " + timeoutMs + " ms)");
                await Task.Delay(5).ConfigureAwait(false);
            }
        }
    }
}
