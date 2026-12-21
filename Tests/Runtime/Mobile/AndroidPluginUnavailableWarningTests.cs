using System;
using System.Text.RegularExpressions;
using NUnit.Framework;
using TurboHTTP.Unity.Mobile.Android;
using UnityEngine;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.Mobile
{
    /// <summary>
    /// An Android player whose Java plugin is missing (the define compiled the bridge but the
    /// .androidlib was left out, #939) logs that once per process instead of failing silently.
    /// </summary>
    [TestFixture]
    public class AndroidPluginUnavailableWarningTests
    {
        [SetUp]
        public void SetUp()
        {
            AndroidBackgroundWorkBridge.ResetPluginUnavailableWarningForTests();
        }

        [TearDown]
        public void TearDown()
        {
            AndroidBackgroundWorkBridge.ResetPluginUnavailableWarningForTests();
        }

        [Test]
        public void MissingPluginClass_IsLoggedOncePerProcess()
        {
            var config = new AndroidBackgroundWorkConfig { PluginClassName = "com.example.MissingPlugin" };
            LogAssert.Expect(LogType.Warning, new Regex(
                @"Background networking is unavailable.*'com\.example\.MissingPlugin'.*InvalidOperationException: class not found"));

            _ = new AndroidBackgroundWorkBridge(config, new MissingClassPlugin());
            _ = new AndroidBackgroundWorkBridge(config, new MissingClassPlugin());

            LogAssert.NoUnexpectedReceived();
            Assert.IsFalse(
                AndroidBackgroundWorkBridge.WarnPluginUnavailableOnce("com.example.MissingPlugin", new InvalidOperationException("again")),
                "the warning is logged once per process");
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
