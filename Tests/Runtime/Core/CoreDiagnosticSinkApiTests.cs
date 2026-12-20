using System.Collections.Generic;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Observability;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// Regression tests for #1069: Core exposes the diagnostic sink publicly
    /// (<see cref="UHttpDiagnostics"/>), so a project without Observability can route or silence
    /// it, and Observability's <see cref="TurboHttpDiagnostics"/> forwards to the same sink.
    /// </summary>
    [TestFixture]
    public class CoreDiagnosticSinkApiTests
    {
        [SetUp]
        public void SetUp()
        {
            TurboDiagnostics.Reset();
        }

        [TearDown]
        public void TearDown()
        {
            TurboDiagnostics.Reset();
        }

        [Test]
        public void CoreSink_IsPublicAndResettable()
        {
            var received = new List<string>();
            UHttpDiagnostics.SetSink(received.Add);
            TurboDiagnostics.Log("through the core sink");
            Assert.AreEqual(new[] { "through the core sink" }, received.ToArray());

            // After the reset the message goes to the default sink (a console warning), not ours.
            UHttpDiagnostics.ResetSink();
            TurboDiagnostics.Log("after reset");
            Assert.AreEqual(1, received.Count, "the replaced sink no longer receives messages");
        }

        [Test]
        public void CoreSink_Null_Silences()
        {
            var received = new List<string>();
            UHttpDiagnostics.SetSink(received.Add);
            UHttpDiagnostics.SetSink(null);
            Assert.DoesNotThrow(() => TurboDiagnostics.Log("dropped"));
            Assert.AreEqual(0, received.Count);
        }

        [Test]
        public void ObservabilityFacade_ForwardsToTheCoreSink()
        {
            var viaObservability = new List<string>();
            TurboHttpDiagnostics.SetSink(viaObservability.Add);
            TurboDiagnostics.Log("first");
            Assert.AreEqual(new[] { "first" }, viaObservability.ToArray());

            // Core replaces the sink Observability installed: both write the same slot.
            var viaCore = new List<string>();
            UHttpDiagnostics.SetSink(viaCore.Add);
            TurboDiagnostics.Log("second");
            Assert.AreEqual(1, viaObservability.Count);
            Assert.AreEqual(new[] { "second" }, viaCore.ToArray());

            // Observability's reset clears the Core-installed sink.
            TurboHttpDiagnostics.ResetSink();
            TurboDiagnostics.Log("third");
            Assert.AreEqual(1, viaCore.Count);
        }
    }
}
