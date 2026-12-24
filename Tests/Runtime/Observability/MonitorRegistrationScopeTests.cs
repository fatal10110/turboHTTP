using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Observability;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Observability
{
    /// <summary>
    /// The monitor registration exists only in the Editor (#1060): in a player nothing reads the hook, and a
    /// startup hook there would root <see cref="MonitorInterceptor"/> in every stripped build. The monitor
    /// itself works in a player whose code configures it.
    /// </summary>
    /// <remarks>
    /// Runs in the Editor and in test players, and without Unity in both halves of <c>Tools~/unit-tests</c>: the
    /// editor harness and the release player assemblies (<c>Shipped/</c>). The attributes are compared by name so
    /// the file stays free of engine references, which that selection needs.
    /// </remarks>
    [TestFixture]
    public class MonitorRegistrationScopeTests
    {
        private bool _savedCaptureEnabled;
        private bool _savedCaptureWithoutViewer;

        [SetUp]
        public void SetUp()
        {
            _savedCaptureEnabled = MonitorInterceptor.CaptureEnabled;
            _savedCaptureWithoutViewer = MonitorInterceptor.CaptureWithoutViewer;
            MonitorInterceptor.ClearHistory();
        }

        [TearDown]
        public void TearDown()
        {
            MonitorInterceptor.ClearHistory();
            MonitorInterceptor.CaptureEnabled = _savedCaptureEnabled;
            MonitorInterceptor.CaptureWithoutViewer = _savedCaptureWithoutViewer;
            ObservabilityModuleRegistration.EnsureRegistered();
        }

        [Test]
        public void StartupHook_IsCompiledOnlyInTheEditor()
        {
            Action register = ObservabilityModuleRegistration.EnsureRegistered;
            var attributes = register.Method.GetCustomAttributes(false).Select(a => a.GetType().Name).ToArray();

#if UNITY_EDITOR
            Assert.That(attributes, Does.Contain("RuntimeInitializeOnLoadMethodAttribute"));
            Assert.That(attributes, Does.Contain("PreserveAttribute"));
#else
            Assert.That(attributes, Does.Not.Contain("RuntimeInitializeOnLoadMethodAttribute"));
            Assert.That(attributes, Does.Not.Contain("PreserveAttribute"));
#endif
        }

        [Test]
        public void EnsureRegistered_RegistersTheMonitorOnlyInTheEditor()
        {
            EditorMonitorHook.Register(null);

            ObservabilityModuleRegistration.EnsureRegistered();

#if UNITY_EDITOR
            Assert.IsTrue(EditorMonitorHook.IsRegistered);
#else
            Assert.IsFalse(EditorMonitorHook.IsRegistered, "a player registers no monitor factory");
#endif
        }

        [Test]
        public void MonitorConfiguredByTheApplication_Captures()
        {
            AssertAsync.Run(async () =>
            {
                MonitorInterceptor.CaptureEnabled = true;
                MonitorInterceptor.CaptureWithoutViewer = true;

                using var client = new UHttpClient(new UHttpClientOptions
                {
                    Transport = new MockTransport(HttpStatusCode.OK),
                    Interceptors = new List<IHttpInterceptor> { new MonitorInterceptor() }
                });

                using (await client.Get("https://example.test/explicit").SendBufferedAsync())
                {
                }

                Assert.AreEqual(1, MonitorInterceptor.HistoryCount);
            });
        }
    }
}
