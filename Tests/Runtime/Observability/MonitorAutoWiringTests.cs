using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Observability;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Observability
{
    /// <summary>
    /// Editor monitor auto-wiring: the monitor is appended whatever <see cref="MonitorInterceptor.CaptureEnabled"/>
    /// is at construction, so enabling it during play applies to existing clients (#1061), and the Play Mode
    /// state is a main-thread-captured flag, so a client built on a pool thread is monitored (#566).
    /// </summary>
    [TestFixture]
    public class MonitorAutoWiringTests
    {
        private bool _savedCaptureEnabled;
        private bool _savedCaptureWithoutViewer;
#if UNITY_EDITOR
        private bool _savedPlayMode;
#endif

        [SetUp]
        public void SetUp()
        {
            _savedCaptureEnabled = MonitorInterceptor.CaptureEnabled;
            _savedCaptureWithoutViewer = MonitorInterceptor.CaptureWithoutViewer;
#if UNITY_EDITOR
            _savedPlayMode = UHttpClient.EditorPlayModeActive;
#endif
            MonitorInterceptor.CaptureWithoutViewer = true;
            MonitorInterceptor.ClearHistory();
            ObservabilityModuleRegistration.EnsureRegistered();
        }

        [TearDown]
        public void TearDown()
        {
            MonitorInterceptor.ClearHistory();
            MonitorInterceptor.CaptureEnabled = _savedCaptureEnabled;
            MonitorInterceptor.CaptureWithoutViewer = _savedCaptureWithoutViewer;
#if UNITY_EDITOR
            UHttpClient.EditorPlayModeActive = _savedPlayMode;
#endif
            ObservabilityModuleRegistration.EnsureRegistered();
        }

#if UNITY_EDITOR // the registration is compiled only in the Editor (#1060)
        [Test]
        public void Factory_AppendsMonitor_WhileCaptureIsDisabled()
        {
            MonitorInterceptor.CaptureEnabled = false;

            var interceptors = new List<IHttpInterceptor>();
            Assert.IsTrue(EditorMonitorHook.TryAppend(interceptors), "capture is checked per request, not at construction");
            Assert.AreEqual(1, interceptors.Count);
            Assert.IsInstanceOf<MonitorInterceptor>(interceptors[0]);
        }

        [Test]
        public void ClientBuiltWithCaptureDisabled_CapturesOnceCaptureIsEnabled()
        {
            AssertAsync.Run(async () =>
            {
                UHttpClient.EditorPlayModeActive = true;
                MonitorInterceptor.CaptureEnabled = false;

                using var client = new UHttpClient(new UHttpClientOptions { Transport = new MockTransport(HttpStatusCode.OK) });

                using (await client.Get("https://example.test/off").SendBufferedAsync())
                {
                }

                Assert.AreEqual(0, MonitorInterceptor.HistoryCount, "nothing is captured while capture is off");

                MonitorInterceptor.CaptureEnabled = true;

                using (await client.Get("https://example.test/on").SendBufferedAsync())
                {
                }

                Assert.AreEqual(1, MonitorInterceptor.HistoryCount, "the existing client is captured once capture is on");
            });
        }

        [Test]
        public void ClientBuiltOnPoolThread_InPlayMode_IsMonitored()
        {
            AssertAsync.Run(async () =>
            {
                UHttpClient.EditorPlayModeActive = true;
                MonitorInterceptor.CaptureEnabled = true;

                // Built on a pool thread, where the engine's Play Mode API is not readable (#566).
                using var client = await Task.Run(
                    () => new UHttpClient(new UHttpClientOptions { Transport = new MockTransport(HttpStatusCode.OK) }));

                using (await client.Get("https://example.test/pool").SendBufferedAsync())
                {
                }

                Assert.AreEqual(1, MonitorInterceptor.HistoryCount, "a client built on a pool thread is monitored");
            });
        }

        [Test]
        public void ClientBuiltOutsidePlayMode_IsNotMonitored()
        {
            AssertAsync.Run(async () =>
            {
                UHttpClient.EditorPlayModeActive = false;
                MonitorInterceptor.CaptureEnabled = true;

                using var client = new UHttpClient(new UHttpClientOptions { Transport = new MockTransport(HttpStatusCode.OK) });

                using (await client.Get("https://example.test/edit").SendBufferedAsync())
                {
                }

                Assert.AreEqual(0, MonitorInterceptor.HistoryCount);
            });
        }
#endif
    }
}
