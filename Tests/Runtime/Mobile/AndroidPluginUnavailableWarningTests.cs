#if UNITY_ANDROID || UNITY_EDITOR
using System;
using System.Collections.Generic;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.Unity.Mobile.Android;

namespace TurboHTTP.Tests.Mobile
{
    /// <summary>
    /// An Android player whose Java plugin is missing (the define compiled the bridge but the
    /// .androidlib was left out, #939) logs that once per process instead of failing silently.
    /// </summary>
    [TestFixture]
    public class AndroidPluginUnavailableWarningTests
    {
        private readonly List<string> _messages = new List<string>();

        [SetUp]
        public void SetUp()
        {
            _messages.Clear();
            AndroidBackgroundWorkBridge.ResetPluginUnavailableWarningForTests();
            TurboDiagnostics.SetSink(message => _messages.Add(message));
        }

        [TearDown]
        public void TearDown()
        {
            TurboDiagnostics.ResetSink();
            AndroidBackgroundWorkBridge.ResetPluginUnavailableWarningForTests();
        }

        [Test]
        public void MissingPluginClass_IsLoggedOncePerProcess()
        {
            var config = new AndroidBackgroundWorkConfig { PluginClassName = "com.example.MissingPlugin" };

            _ = new AndroidBackgroundWorkBridge(config, new MissingClassPlugin());
            _ = new AndroidBackgroundWorkBridge(config, new MissingClassPlugin());

            Assert.AreEqual(1, _messages.Count, "the warning is logged once per process");
            StringAssert.Contains("Background networking is unavailable", _messages[0]);
            StringAssert.Contains("'com.example.MissingPlugin'", _messages[0]);
            StringAssert.Contains("InvalidOperationException", _messages[0]);
            StringAssert.DoesNotContain("class not found", _messages[0], "the exception text is not logged");
            Assert.IsFalse(
                AndroidBackgroundWorkBridge.WarnPluginUnavailableOnce("com.example.MissingPlugin", new InvalidOperationException("again")));
        }

        [Test]
        public void ThrowingSink_DoesNotEscapeTheConstructor()
        {
            TurboDiagnostics.SetSink(_ => throw new InvalidOperationException("sink failed"));
            var config = new AndroidBackgroundWorkConfig { PluginClassName = "com.example.MissingPlugin" };

            Assert.DoesNotThrow(() => _ = new AndroidBackgroundWorkBridge(config, new MissingClassPlugin()));
        }

        private sealed class MissingClassPlugin : IAndroidBackgroundPlugin
        {
            public bool EnsureInitialized() => throw new InvalidOperationException("class not found");

            public bool BeginGuard(string scopeId, int graceMilliseconds) => throw new InvalidOperationException("class not found");

            public void EndGuard(string scopeId) => throw new InvalidOperationException("class not found");

            public bool EnqueueDeferredWork(string dedupeKey) => throw new InvalidOperationException("class not found");

            public void CancelDeferredWork(string dedupeKey) => throw new InvalidOperationException("class not found");
        }
    }
}
#endif
