using System.Collections;
using UnityEngine.Scripting;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.Transport.Http2
{
    // In its own file: the .NET unit job skips a file that names the engine, and the fixture has to stay in it.
    public sealed partial class Http2ConnectionSplitReadTests
    {
        /// <summary>
        /// Gives the main thread back for one frame after every test. The test runner does not yield between
        /// synchronous tests, so this fixture held a phone's main thread for more than 90 s, which the device runs
        /// flag as a stall (#1724). It runs after the [TearDown] with the leak check, which therefore still sees the
        /// state the test left, and before the [SetUp] of the next test takes its counters.
        /// </summary>
        // [Preserve]: only the test runner's reflection calls it. Stripped from a player, it would be missed silently.
        [UnityTearDown, Preserve]
        public IEnumerator YieldOneFrameAfterEachTest()
        {
            yield return null;
        }
    }
}
