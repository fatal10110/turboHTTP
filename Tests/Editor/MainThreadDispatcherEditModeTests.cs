using System;
using System.Collections.Generic;
using NUnit.Framework;
using TurboHTTP.Unity;

namespace TurboHTTP.Tests.Editor
{
    /// <summary>
    /// Main-thread <see cref="MainThreadDispatcher.Enqueue"/> outside Play Mode (#968): nothing drains the
    /// dispatcher queue there, so the work goes to a later editor tick, never inline.
    /// </summary>
    public class MainThreadDispatcherEditModeTests
    {
        [Test]
        public void Enqueue_InEditMode_DefersToEditorTick()
        {
            var deferred = new List<Action>();
            MainThreadDispatcher.EditModeDeferOverride = deferred.Add;
            try
            {
                var ran = 0;
                MainThreadDispatcher.Enqueue(() => ran++);
                Assert.AreEqual(0, ran, "Enqueue never runs the work inline");
                Assert.AreEqual(1, deferred.Count, "the work went to the editor tick");

                // A finished Play session leaves the dispatcher in a terminal state; edit-mode work still runs.
                MainThreadDispatcher.BeginShutdown(
                    "edit-mode test: simulated Play Mode exit",
                    MainThreadDispatcherLifecycleState.Reloading);
                MainThreadDispatcher.Enqueue(() => ran++);
                Assert.AreEqual(2, deferred.Count, "a terminal Play-session state does not drop edit-mode work");

                foreach (var work in deferred)
                    work();
                Assert.AreEqual(2, ran);
            }
            finally
            {
                MainThreadDispatcher.EditModeDeferOverride = null;
                MainThreadDispatcher.ResetStaticState();
            }
        }
    }
}
