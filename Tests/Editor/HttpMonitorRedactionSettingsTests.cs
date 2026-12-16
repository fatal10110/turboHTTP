using NUnit.Framework;
using TurboHTTP.Editor;
using TurboHTTP.Observability;
using UnityEditor;
using UnityEngine;

namespace TurboHTTP.Tests.Editor
{
    /// <summary>
    /// #92: Monitor preferences for capture-time redaction, capture-while-closed and the byte budget,
    /// and the window's viewer registration (capture only while it is open). #1014: preferences are applied
    /// only when they change and never replace a policy application code installed.
    /// </summary>
    [TestFixture]
    public class HttpMonitorRedactionSettingsTests
    {
        private bool _savedRedact;
        private bool _savedCaptureWhileClosed;
        private int _savedBudgetMb;
        private int _savedHistoryCapacityPref;
        private RedactionPolicy _savedPolicy;
        private bool _savedCaptureWithoutViewer;
        private long _savedMaxTotalCaptureBytes;
        private int _savedHistoryCapacity;

        [SetUp]
        public void SetUp()
        {
            _savedRedact = TurboHttpSettings.RedactCapturedSecrets;
            _savedCaptureWhileClosed = TurboHttpSettings.CaptureWhileMonitorClosed;
            _savedBudgetMb = TurboHttpSettings.MaxTotalCaptureMb;
            _savedHistoryCapacityPref = TurboHttpSettings.HistoryCapacity;
            _savedPolicy = MonitorInterceptor.RedactionPolicy;
            _savedCaptureWithoutViewer = MonitorInterceptor.CaptureWithoutViewer;
            _savedMaxTotalCaptureBytes = MonitorInterceptor.MaxTotalCaptureBytes;
            _savedHistoryCapacity = MonitorInterceptor.HistoryCapacity;
            CloseAllMonitorWindows();

            // Known baseline: preferences applied, policy owned by the preferences.
            MonitorInterceptor.RedactionPolicy = RedactionPolicy.Default;
            TurboHttpSettings.RedactCapturedSecrets = true;
            TurboHttpSettings.CaptureWhileMonitorClosed = false;
            TurboHttpSettings.MaxTotalCaptureMb = 32;
            TurboHttpSettings.HistoryCapacity = 1000;
            TurboHttpSettings.ApplyMonitorPreferences();
        }

        [TearDown]
        public void TearDown()
        {
            TurboHttpSettings.RedactCapturedSecrets = _savedRedact;
            TurboHttpSettings.CaptureWhileMonitorClosed = _savedCaptureWhileClosed;
            TurboHttpSettings.MaxTotalCaptureMb = _savedBudgetMb;
            TurboHttpSettings.HistoryCapacity = _savedHistoryCapacityPref;
            TurboHttpSettings.ApplyMonitorPreferences();
            MonitorInterceptor.RedactionPolicy = _savedPolicy;
            MonitorInterceptor.CaptureWithoutViewer = _savedCaptureWithoutViewer;
            MonitorInterceptor.MaxTotalCaptureBytes = _savedMaxTotalCaptureBytes;
            MonitorInterceptor.HistoryCapacity = _savedHistoryCapacity;
            CloseAllMonitorWindows();
        }

        [Test]
        public void ApplyPreferences_SetsRedactionCaptureGateAndBudget()
        {
            TurboHttpSettings.RedactCapturedSecrets = false;
            TurboHttpSettings.CaptureWhileMonitorClosed = true;
            TurboHttpSettings.MaxTotalCaptureMb = 7;
            TurboHttpSettings.ApplyMonitorPreferences();

            Assert.AreSame(RedactionPolicy.None, MonitorInterceptor.RedactionPolicy);
            Assert.IsTrue(MonitorInterceptor.CaptureWithoutViewer);
            Assert.AreEqual(7L * 1024 * 1024, MonitorInterceptor.MaxTotalCaptureBytes);

            TurboHttpSettings.RedactCapturedSecrets = true;
            TurboHttpSettings.CaptureWhileMonitorClosed = false;
            TurboHttpSettings.ApplyMonitorPreferences();

            Assert.AreSame(RedactionPolicy.Default, MonitorInterceptor.RedactionPolicy);
            Assert.IsFalse(MonitorInterceptor.CaptureWithoutViewer);
        }

        [Test]
        public void EnteredPlayMode_KeepsPolicyInstalledByApplicationCode()
        {
            // What a [RuntimeInitializeOnLoadMethod(BeforeSceneLoad)] initializer does before the
            // EnteredPlayMode callback runs.
            var custom = RedactionPolicy.Default.WithSensitiveHeaders("X-Session");
            MonitorInterceptor.RedactionPolicy = custom;
            MonitorInterceptor.HistoryCapacity = 77;

            TurboHttpSettings.OnPlayModeStateChanged(PlayModeStateChange.EnteredPlayMode);

            Assert.AreSame(custom, MonitorInterceptor.RedactionPolicy);
            Assert.AreEqual(77, MonitorInterceptor.HistoryCapacity);
        }

        [Test]
        public void PreferenceToggle_NeverReplacesCustomPolicy()
        {
            var custom = RedactionPolicy.Default.WithSensitiveHeaders("X-Session");
            MonitorInterceptor.RedactionPolicy = custom;

            TurboHttpSettings.RedactCapturedSecrets = false;
            TurboHttpSettings.ApplyMonitorPreferences();
            Assert.AreSame(custom, MonitorInterceptor.RedactionPolicy);

            TurboHttpSettings.RedactCapturedSecrets = true;
            TurboHttpSettings.ApplyMonitorPreferences();
            Assert.AreSame(custom, MonitorInterceptor.RedactionPolicy);
            Assert.IsTrue(TurboHttpSettings.IsCustomRedactionPolicy(custom));
        }

        [Test]
        public void ChangedPreference_IsAppliedAgain()
        {
            MonitorInterceptor.HistoryCapacity = 77;

            TurboHttpSettings.HistoryCapacity = 500;
            TurboHttpSettings.ApplyMonitorPreferences();

            Assert.AreEqual(500, MonitorInterceptor.HistoryCapacity);
        }

        [Test]
        public void MaxTotalCaptureMb_IsClamped()
        {
            TurboHttpSettings.MaxTotalCaptureMb = 0;
            Assert.AreEqual(1, TurboHttpSettings.MaxTotalCaptureMb);
            TurboHttpSettings.MaxTotalCaptureMb = 100000;
            Assert.AreEqual(1024, TurboHttpSettings.MaxTotalCaptureMb);
        }

        [Test]
        public void MonitorWindow_AttachesViewerOnlyWhileOpen()
        {
            var before = MonitorInterceptor.ViewerCount;

            HttpMonitorWindow.ShowWindow();
            Assert.AreEqual(before + 1, MonitorInterceptor.ViewerCount);

            CloseAllMonitorWindows();
            Assert.AreEqual(before, MonitorInterceptor.ViewerCount);
        }

        private static void CloseAllMonitorWindows()
        {
            var windows = Resources.FindObjectsOfTypeAll<HttpMonitorWindow>();
            for (int i = 0; i < windows.Length; i++)
            {
                if (windows[i] != null)
                    windows[i].Close();
            }
        }
    }
}
