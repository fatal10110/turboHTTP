using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Unity;

namespace TurboHTTP.Tests.Editor
{
    /// <summary>
    /// In-order work on the main thread outside Play Mode runs inline even when the dispatcher is ready (#1875):
    /// nothing drains the queue there. MainThreadDispatcherInlineConditionTests has the Play Mode side.
    /// </summary>
    public class MainThreadDispatcherEditModeInlineTests
    {
        [Test]
        public void InOrderWork_ReadyDispatcherOutsidePlayMode_RunsInline()
        {
            // The dispatcher cannot be created in Edit Mode; only its state is read here.
            var state = typeof(MainThreadDispatcher).GetField("_state", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(state);
            var saved = state.GetValue(null);
            state.SetValue(null, (int)MainThreadDispatcherLifecycleState.Ready);
            try
            {
                var ran = 0;
                var inOrder = MainThreadDispatcher.ExecuteInOrderAsync(() => ran++);
                var lifecycle = MainThreadDispatcher.ExecuteLifecycleInOrderAsync(() => ran++);

                Assert.AreEqual(TaskStatus.RanToCompletion, inOrder.Status);
                Assert.AreEqual(TaskStatus.RanToCompletion, lifecycle.Status);
                Assert.AreEqual(2, ran);
            }
            finally
            {
                state.SetValue(null, saved);
            }
        }
    }
}
