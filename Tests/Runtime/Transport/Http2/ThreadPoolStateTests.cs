using System;
using NUnit.Framework;
using TurboHTTP.Tests.Transport.Http2.Helpers;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>What the message of a failed leak check says about the thread pool (#1719).</summary>
    [TestFixture]
    public class ThreadPoolStateTests
    {
        // The queue of a worker thread, as the class library of Unity's Mono and IL2CPP lays it out.
#pragma warning disable IDE0052 // read by reflection
        private sealed class WorkerQueue
        {
            private object[] m_array;
            private int m_headIndex;
            private int m_tailIndex;

            internal WorkerQueue(int head, int tail, params object[] slots) => Set(head, tail, slots);

            internal void Set(int head, int tail, params object[] slots)
            {
                m_array = slots;
                m_headIndex = head;
                m_tailIndex = tail;
            }
        }

        // One segment of the queue all workers share.
        private sealed class Segment
        {
            private readonly object[] nodes;
            private readonly Segment Next;

            internal Segment(Segment next, params object[] items)
            {
                Next = next;
                nodes = items;
            }
        }
#pragma warning restore IDE0052

        private static readonly Action NoChange = () => { };

        private static string Describe(WorkerQueue queue, Action pause) =>
            ThreadPoolState.DescribeQueues(new object[] { null, queue }, pause);

        private static string Expected(int items, string lost) =>
            $"worker queues=1, items in them={items}, items no worker can see: {lost}";

        [TestCase(0, 2, "a", "b", null, null, 2, "none", TestName = "ItemsBetweenTheIndexes_AreWaiting")]
        [TestCase(3, 5, "b", null, null, "a", 2, "none", TestName = "ItemsAcrossTheRingsEnd_AreWaiting")]
        [TestCase(3, 3, null, null, "a", null, 1, "String (slot 2, head 3, tail 3)", TestName = "ItemBeforeTheHead_IsLost")]
        [TestCase(3, 4, null, null, "a", "b", 2, "String (slot 2, head 3, tail 4)", TestName = "ItemPushedAfterALostOne_IsWaiting")]
        [TestCase(4, 3, null, null, "a", null, 1, "String (slot 2, head 4, tail 3)", TestName = "ItemBelowAHeadPastTheTail_IsLost")]
        [TestCase(2, 2, null, null, null, null, 0, "none", TestName = "EmptyQueue_HasNothing")]
        public void UnchangedQueue(int head, int tail, string s0, string s1, string s2, string s3, int items, string lost)
        {
            Assert.AreEqual(Expected(items, lost), Describe(new WorkerQueue(head, tail, s0, s1, s2, s3), NoChange));
        }

        // The first look sees "a" in slot 2 outside head 2 and tail 2. What the queue looks like afterwards decides.
        [TestCase(2, 3, "a", TestName = "TailAdvancedOverTheItem_IsNotLost")]
        [TestCase(1, 3, "a", TestName = "HeadRestoredBelowTheItem_IsNotLost")]
        [TestCase(2, 2, null, TestName = "SlotClearedAfterTheIndexMoved_IsNotLost")]
        [TestCase(2, 2, "b", TestName = "SlotReusedByAnotherItem_IsNotLost")]
        public void QueueChangesBetweenTheLooks(int head, int tail, string slot2)
        {
            // Whichever confirming look sees the change, it clears the item, even when it is the last one.
            for (int changeAt = 1; changeAt <= ThreadPoolState.ConfirmingLooks; changeAt++)
            {
                var queue = new WorkerQueue(2, 2, null, null, "a", null);
                int pauses = 0;

                string text = Describe(queue, () =>
                {
                    if (++pauses == changeAt)
                        queue.Set(head, tail, null, null, slot2, null);
                });

                Assert.AreEqual(Expected(1, "none"), text, $"changed before look {changeAt}");
                Assert.AreEqual(changeAt, pauses, "no look after the last suspect is cleared");
            }
        }

        [Test]
        public void ItemStillOutsideOnEveryLook_IsLost_WithTheLatestIndexes()
        {
            var queue = new WorkerQueue(3, 3, null, null, "a", null);
            int pauses = 0;

            // The worker goes on: it queued and ran another item, and the lost one stays where it is.
            string text = Describe(queue, () =>
            {
                pauses++;
                queue.Set(4, 4, null, null, "a", null);
            });

            Assert.AreEqual(Expected(1, "String (slot 2, head 4, tail 4)"), text);
            Assert.AreEqual(ThreadPoolState.ConfirmingLooks, pauses);
        }

        [Test]
        public void OneOfTwoSuspectsCleared_NamesOnlyTheOther()
        {
            var queue = new WorkerQueue(0, 0, null, "a", null, "b");

            string text = Describe(queue, () => queue.Set(0, 0, null, null, null, "b"));

            Assert.AreEqual(Expected(2, "String (slot 3, head 0, tail 0)"), text);
        }

        [Test]
        public void NothingOutsideOnTheFirstLook_DoesNotPause()
        {
            var queue = new WorkerQueue(0, 1, "a", null, null, null);

            Assert.AreEqual(Expected(1, "none"), Describe(queue, () => Assert.Fail("paused")));
        }

        [Test]
        public void GlobalQueue_CountsTheItemsOfEverySegment()
        {
            var last = new Segment(null, "c", null);

            Assert.AreEqual(
                "global queue items=2 (String; String), thread requests=3",
                ThreadPoolState.DescribeSegments(new Segment(last, null, "b"), 3));
            Assert.AreEqual(
                "global queue items=0, thread requests=0",
                ThreadPoolState.DescribeSegments(new Segment(null, null, null), 0));
        }

        [Test]
        public void GlobalQueue_NamesTheFirstEightItemsOnly()
        {
            string text = ThreadPoolState.DescribeSegments(
                new Segment(null, 1, 2, 3, 4, 5, 6, 7, 8, "ninth"), null);

            StringAssert.StartsWith("global queue items=9 (Int32; ", text);
            StringAssert.DoesNotContain("String", text);
            StringAssert.EndsWith("; ...), thread requests=unknown", text);
        }

        [Test]
        public void Describe_NeverThrowsAndNamesTheWorkers()
        {
            StringAssert.StartsWith("thread pool: busy workers=", ThreadPoolState.Describe());
            StringAssert.Contains("; global queue", ThreadPoolState.Describe());
        }
    }
}
