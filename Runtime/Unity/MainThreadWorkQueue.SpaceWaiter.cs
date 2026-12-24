using System.Threading.Tasks;

namespace TurboHTTP.Unity
{
    internal sealed partial class MainThreadWorkQueue
    {
        /// <summary>
        /// User work waiting for a slot. The task completes when the queue takes the item and fails or is
        /// canceled when it never will.
        /// </summary>
        private sealed class SpaceWaiter : TaskCompletionSource<bool>
        {
            public SpaceWaiter(IMainThreadDispatchWorkItem workItem, bool isLifecycle)
                : base(TaskCreationOptions.RunContinuationsAsynchronously)
            {
                WorkItem = workItem;
                IsLifecycle = isLifecycle;
            }

            public IMainThreadDispatchWorkItem WorkItem { get; }
            public bool IsLifecycle { get; }
        }
    }
}
