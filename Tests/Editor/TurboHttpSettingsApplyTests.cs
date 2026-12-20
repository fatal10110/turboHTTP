using NUnit.Framework;
using TurboHTTP.Editor;
using TurboHTTP.Observability;

namespace TurboHTTP.Tests.Editor
{
    /// <summary>
    /// #1012: a <see cref="TurboHttpSettings"/> preference set from code reaches the running monitor at once,
    /// without a separate <c>ApplyMonitorPreferences</c> call, and keeps the #1014 rules (a custom policy is
    /// never replaced; an unchanged preference does not overwrite a value application code installed).
    /// </summary>
    [TestFixture]
    public class TurboHttpSettingsApplyTests
    {
        private bool _savedEnableMonitorPref;
        private int _savedHistoryCapacityPref;
        private int _savedMaxCaptureSizeMbPref;
        private int _savedBinaryPreviewKbPref;
        private int _savedMaxTotalCaptureMbPref;
        private bool _savedMaskHeadersPref;
        private bool _savedRedactPref;
        private bool _savedCaptureWhileClosedPref;

        private bool _savedCaptureEnabled;
        private int _savedHistoryCapacity;
        private int _savedMaxCaptureSizeBytes;
        private int _savedBinaryPreviewBytes;
        private long _savedMaxTotalCaptureBytes;
        private bool _savedCaptureWithoutViewer;
        private RedactionPolicy _savedPolicy;
        private bool _savedWindowMaskHeaders;

        [SetUp]
        public void SetUp()
        {
            _savedEnableMonitorPref = TurboHttpSettings.EnableMonitor;
            _savedHistoryCapacityPref = TurboHttpSettings.HistoryCapacity;
            _savedMaxCaptureSizeMbPref = TurboHttpSettings.MaxCaptureSizeMb;
            _savedBinaryPreviewKbPref = TurboHttpSettings.BinaryPreviewKb;
            _savedMaxTotalCaptureMbPref = TurboHttpSettings.MaxTotalCaptureMb;
            _savedMaskHeadersPref = TurboHttpSettings.MaskConfidentialHeaders;
            _savedRedactPref = TurboHttpSettings.RedactCapturedSecrets;
            _savedCaptureWhileClosedPref = TurboHttpSettings.CaptureWhileMonitorClosed;

            _savedCaptureEnabled = MonitorInterceptor.CaptureEnabled;
            _savedHistoryCapacity = MonitorInterceptor.HistoryCapacity;
            _savedMaxCaptureSizeBytes = MonitorInterceptor.MaxCaptureSizeBytes;
            _savedBinaryPreviewBytes = MonitorInterceptor.BinaryPreviewBytes;
            _savedMaxTotalCaptureBytes = MonitorInterceptor.MaxTotalCaptureBytes;
            _savedCaptureWithoutViewer = MonitorInterceptor.CaptureWithoutViewer;
            _savedPolicy = MonitorInterceptor.RedactionPolicy;
            _savedWindowMaskHeaders = HttpMonitorWindow.DefaultMaskConfidentialHeaders;

            // Known baseline: every preference applied, policy owned by the preferences.
            MonitorInterceptor.RedactionPolicy = RedactionPolicy.Default;
            TurboHttpSettings.EnableMonitor = true;
            TurboHttpSettings.HistoryCapacity = 1000;
            TurboHttpSettings.MaxCaptureSizeMb = 5;
            TurboHttpSettings.BinaryPreviewKb = 64;
            TurboHttpSettings.MaxTotalCaptureMb = 32;
            TurboHttpSettings.MaskConfidentialHeaders = true;
            TurboHttpSettings.RedactCapturedSecrets = true;
            TurboHttpSettings.CaptureWhileMonitorClosed = false;
            TurboHttpSettings.ApplyMonitorPreferences();
        }

        [TearDown]
        public void TearDown()
        {
            // EditorPrefs persist across sessions: restore the user's preferences, then the statics.
            TurboHttpSettings.EnableMonitor = _savedEnableMonitorPref;
            TurboHttpSettings.HistoryCapacity = _savedHistoryCapacityPref;
            TurboHttpSettings.MaxCaptureSizeMb = _savedMaxCaptureSizeMbPref;
            TurboHttpSettings.BinaryPreviewKb = _savedBinaryPreviewKbPref;
            TurboHttpSettings.MaxTotalCaptureMb = _savedMaxTotalCaptureMbPref;
            TurboHttpSettings.MaskConfidentialHeaders = _savedMaskHeadersPref;
            TurboHttpSettings.RedactCapturedSecrets = _savedRedactPref;
            TurboHttpSettings.CaptureWhileMonitorClosed = _savedCaptureWhileClosedPref;
            TurboHttpSettings.ApplyMonitorPreferences();

            MonitorInterceptor.CaptureEnabled = _savedCaptureEnabled;
            MonitorInterceptor.HistoryCapacity = _savedHistoryCapacity;
            MonitorInterceptor.MaxCaptureSizeBytes = _savedMaxCaptureSizeBytes;
            MonitorInterceptor.BinaryPreviewBytes = _savedBinaryPreviewBytes;
            MonitorInterceptor.MaxTotalCaptureBytes = _savedMaxTotalCaptureBytes;
            MonitorInterceptor.CaptureWithoutViewer = _savedCaptureWithoutViewer;
            MonitorInterceptor.RedactionPolicy = _savedPolicy;
            HttpMonitorWindow.DefaultMaskConfidentialHeaders = _savedWindowMaskHeaders;
        }

        [Test]
        public void RedactCapturedSecrets_SetFromCode_SwitchesPolicyImmediately()
        {
            TurboHttpSettings.RedactCapturedSecrets = false;
            Assert.AreSame(RedactionPolicy.None, MonitorInterceptor.RedactionPolicy);

            TurboHttpSettings.RedactCapturedSecrets = true;
            Assert.AreSame(RedactionPolicy.Default, MonitorInterceptor.RedactionPolicy);
        }

        [Test]
        public void RedactCapturedSecrets_SetFromCode_KeepsCustomPolicy()
        {
            var custom = RedactionPolicy.Default.WithSensitiveHeaders("X-Session");
            MonitorInterceptor.RedactionPolicy = custom;

            TurboHttpSettings.RedactCapturedSecrets = false;
            Assert.AreSame(custom, MonitorInterceptor.RedactionPolicy);

            TurboHttpSettings.RedactCapturedSecrets = true;
            Assert.AreSame(custom, MonitorInterceptor.RedactionPolicy);
        }

        [Test]
        public void EnableMonitor_SetFromCode_AppliesImmediately()
        {
            TurboHttpSettings.EnableMonitor = false;
            Assert.IsFalse(MonitorInterceptor.CaptureEnabled);

            TurboHttpSettings.EnableMonitor = true;
            Assert.IsTrue(MonitorInterceptor.CaptureEnabled);
        }

        [Test]
        public void CaptureWhileMonitorClosed_SetFromCode_AppliesImmediately()
        {
            TurboHttpSettings.CaptureWhileMonitorClosed = true;
            Assert.IsTrue(MonitorInterceptor.CaptureWithoutViewer);

            TurboHttpSettings.CaptureWhileMonitorClosed = false;
            Assert.IsFalse(MonitorInterceptor.CaptureWithoutViewer);
        }

        [Test]
        public void MaskConfidentialHeaders_SetFromCode_AppliesImmediately()
        {
            TurboHttpSettings.MaskConfidentialHeaders = false;
            Assert.IsFalse(HttpMonitorWindow.DefaultMaskConfidentialHeaders);

            TurboHttpSettings.MaskConfidentialHeaders = true;
            Assert.IsTrue(HttpMonitorWindow.DefaultMaskConfidentialHeaders);
        }

        [Test]
        public void SizePreferences_SetFromCode_ApplyClampedValuesImmediately()
        {
            TurboHttpSettings.HistoryCapacity = 222;
            TurboHttpSettings.MaxCaptureSizeMb = 7;
            TurboHttpSettings.BinaryPreviewKb = 13;
            TurboHttpSettings.MaxTotalCaptureMb = 9;

            Assert.AreEqual(222, MonitorInterceptor.HistoryCapacity);
            Assert.AreEqual(7 * 1024 * 1024, MonitorInterceptor.MaxCaptureSizeBytes);
            Assert.AreEqual(13 * 1024, MonitorInterceptor.BinaryPreviewBytes);
            Assert.AreEqual(9L * 1024 * 1024, MonitorInterceptor.MaxTotalCaptureBytes);

            // Out-of-range values reach the monitor clamped, as the getters report them.
            TurboHttpSettings.HistoryCapacity = 1;
            TurboHttpSettings.MaxTotalCaptureMb = 100000;

            Assert.AreEqual(10, MonitorInterceptor.HistoryCapacity);
            Assert.AreEqual(1024L * 1024 * 1024, MonitorInterceptor.MaxTotalCaptureBytes);
        }

        [Test]
        public void UnchangedPreference_SetFromCode_KeepsValueInstalledByApplicationCode()
        {
            // #1014: application code owns a static until that preference changes.
            MonitorInterceptor.HistoryCapacity = 77;

            TurboHttpSettings.HistoryCapacity = 1000;

            Assert.AreEqual(77, MonitorInterceptor.HistoryCapacity);
        }
    }
}
