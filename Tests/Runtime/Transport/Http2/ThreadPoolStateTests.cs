using System.Text;
using NUnit.Framework;
using TurboHTTP.Tests.Transport.Http2.Helpers;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>What the message of a failed leak check says about the thread pool (#1719).</summary>
    [TestFixture]
    public class ThreadPoolStateTests
    {
        // The queue of a worker thread, as the class library of Unity's Mono and IL2CPP lays it out.
#pragma warning disable CS0649, CS0414, IDE0052 // read by reflection
        private sealed class WorkerQueue
        {
            private readonly object[] m_array;
            private readonly int m_headIndex;
            private readonly int m_tailIndex;

            internal WorkerQueue(int head, int tail, params object[] slots)
            {
                m_array = slots;
                m_headIndex = head;
                m_tailIndex = tail;
            }
        }
#pragma warning restore CS0649, CS0414, IDE0052

        [TestCase(0, 2, "a", "b", null, null, 2, 0, TestName = "ItemsBetweenTheIndexes_AreWaiting")]
        [TestCase(3, 5, "b", null, null, "a", 2, 0, TestName = "ItemsAcrossTheRingsEnd_AreWaiting")]
        [TestCase(3, 3, null, null, "a", null, 0, 1, TestName = "ItemBeforeTheHead_IsLost")]
        [TestCase(3, 4, null, null, "a", "b", 1, 1, TestName = "ItemPushedAfterALostOne_IsWaiting")]
        [TestCase(2, 2, null, null, null, null, 0, 0, TestName = "EmptyQueue_HasNothing")]
        public void AppendLostItems(int head, int tail, string s0, string s1, string s2, string s3, int waiting, int lost)
        {
            var text = new StringBuilder();

            Assert.AreEqual(waiting, ThreadPoolState.AppendLostItems(text, new WorkerQueue(head, tail, s0, s1, s2, s3), out int found));

            Assert.AreEqual(lost, found);
            Assert.AreEqual(lost == 0 ? "" : $"String (slot 2, head {head}, tail {tail})", text.ToString());
        }

        [Test]
        public void Describe_NeverThrowsAndNamesTheWorkers()
        {
            StringAssert.StartsWith("thread pool: busy workers=", ThreadPoolState.Describe());
        }
    }
}
