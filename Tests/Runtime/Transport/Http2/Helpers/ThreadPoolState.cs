using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using System.Threading;

namespace TurboHTTP.Tests.Transport.Http2.Helpers
{
    /// <summary>
    /// The state of the thread pool, for the message of a failed leak check (#1719). On the class library of Unity's
    /// Mono and IL2CPP it also looks for lost work: each worker has a queue of its own, a ring between a head and a
    /// tail index, and both its owner and the workers that steal from it look only between the two. An item outside
    /// them never runs, and an <c>await</c> whose continuation it is never resumes.
    /// <para>A worker that takes an item moves the index first and clears the slot after, and the fields are read one
    /// by one while the workers go on, so one look proves nothing. An item is named only when the same object was in
    /// the same slot and outside newly read indexes on the first look and on each of <see cref="ConfirmingLooks"/>
    /// later ones, <see cref="PauseMs"/> ms apart. The one harmless case left is a worker that stood still between
    /// those two steps the whole time. A hit does not say how the item got there. "None" does not prove that nothing
    /// was lost: a later item may have taken the slot. .NET has other queues, and a stripped player may lack the
    /// fields: then the line says that it cannot tell.</para>
    /// <para>The global queue is counted too (#1719).</para>
    /// </summary>
    internal static class ThreadPoolState
    {
        private const BindingFlags AnyMember =
            BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        internal const int ConfirmingLooks = 5;
        private const int PauseMs = 5;

        /// <summary>An item seen outside the indexes of its queue, and the indexes of the latest look.</summary>
        private struct Suspect
        {
            internal object Queue;
            internal object Item;
            internal int Slot;
            internal int Head;
            internal int Tail;
        }

        internal static string Describe()
        {
            ThreadPool.GetMinThreads(out int minimum, out _);
            ThreadPool.GetMaxThreads(out int maximum, out _);
            ThreadPool.GetAvailableThreads(out int available, out _);
            return $"thread pool: busy workers={maximum - available}, minimum={minimum}, maximum={maximum}, "
                + $"processors={Environment.ProcessorCount}; {DescribeGlobalQueue()}; {DescribeWorkerQueues()}";
        }

        /// <summary>
        /// The queue every worker shares: work queued from a thread outside the pool waits here. Items that stay in it
        /// while the busy workers rise mean a starved pool, not a lost item.
        /// </summary>
        private static string DescribeGlobalQueue()
        {
            try
            {
                var globals = typeof(ThreadPool).Assembly.GetType("System.Threading.ThreadPoolGlobals");
                object queue = globals?.GetField("workQueue", AnyMember)?.GetValue(null);
                object head = queue?.GetType().GetField("queueHead", AnyMember)?.GetValue(queue);
                return head == null
                    ? "global queue: not readable on this runtime"
                    : DescribeSegments(head, queue.GetType().GetField("numOutstandingThreadRequests", AnyMember)?.GetValue(queue));
            }
            catch (Exception ex)
            {
                // A diagnostic must not replace the failure it describes.
                return "global queue: not readable (" + ex.GetType().Name + ")";
            }
        }

        /// <summary>
        /// Counts the items from <paramref name="head"/> to the last segment and names the first few. The workers go on
        /// meanwhile, so the count is approximate.
        /// </summary>
        internal static string DescribeSegments(object head, object threadRequests)
        {
            const int named = 8;
            int items = 0;
            var names = new StringBuilder();
            for (object segment = head; segment != null;
                 segment = segment.GetType().GetField("Next", AnyMember).GetValue(segment))
            {
                foreach (object item in (Array)segment.GetType().GetField("nodes", AnyMember).GetValue(segment))
                {
                    // A worker clears the slot of an item it takes.
                    if (item != null && ++items <= named)
                        names.Append(items == 1 ? " (" : "; ").Append(DescribeItem(item));
                }
            }

            if (items > 0)
                names.Append(items > named ? "; ...)" : ")");
            return "global queue items=" + items + names + ", thread requests=" + (threadRequests ?? "unknown");
        }

        private static string DescribeWorkerQueues()
        {
            try
            {
                var type = typeof(ThreadPool).Assembly.GetType("System.Threading.ThreadPoolWorkQueue");
                object all = type?.GetField("allThreadQueues", AnyMember)?.GetValue(null);
                if (!(all?.GetType().GetField("m_array", AnyMember)?.GetValue(all) is Array queues))
                    return "worker queues: not readable on this runtime";

                return DescribeQueues(queues, () => Thread.Sleep(PauseMs));
            }
            catch (Exception ex)
            {
                // A diagnostic must not replace the failure it describes.
                return "worker queues: not readable (" + ex.GetType().Name + ")";
            }
        }

        /// <summary>
        /// Counts the items of <paramref name="queues"/> and names the lost ones. Calls <paramref name="pause"/> before
        /// each confirming look, and not at all when the first look found nothing outside the indexes.
        /// </summary>
        internal static string DescribeQueues(Array queues, Action pause)
        {
            int count = 0;
            int items = 0;
            var suspects = new List<Suspect>();
            foreach (object queue in queues)
            {
                if (queue == null)
                    continue;
                count++;
                items += CountItems(queue, suspects);
            }

            for (int look = 0; look < ConfirmingLooks && suspects.Count > 0; look++)
            {
                pause();
                KeepThoseStillOutside(suspects);
            }

            var text = new StringBuilder();
            text.Append("worker queues=").Append(count).Append(", items in them=").Append(items)
                .Append(", items no worker can see: ").Append(suspects.Count == 0 ? "none" : "");
            for (int i = 0; i < suspects.Count; i++)
            {
                var lost = suspects[i];
                text.Append(i == 0 ? "" : "; ").Append(DescribeItem(lost.Item)).Append(" (slot ").Append(lost.Slot)
                    .Append(", head ").Append(lost.Head).Append(", tail ").Append(lost.Tail).Append(')');
            }

            return text.ToString();
        }

        /// <summary>The first look: returns the number of items in the queue, adds those outside its indexes.</summary>
        private static int CountItems(object queue, List<Suspect> suspects)
        {
            var slots = ReadQueue(queue, out int head, out int tail);
            int items = 0;
            for (int slot = 0; slot < slots.Length; slot++)
            {
                object item = slots.GetValue(slot);
                if (item == null)
                    continue;

                items++;
                if (IsOutside(slot, slots.Length, head, tail))
                    suspects.Add(new Suspect { Queue = queue, Item = item, Slot = slot, Head = head, Tail = tail });
            }

            return items;
        }

        private static void KeepThoseStillOutside(List<Suspect> suspects)
        {
            for (int i = suspects.Count - 1; i >= 0; i--)
            {
                var suspect = suspects[i];
                var slots = ReadQueue(suspect.Queue, out suspect.Head, out suspect.Tail);
                if (ReferenceEquals(slots.GetValue(suspect.Slot), suspect.Item)
                    && IsOutside(suspect.Slot, slots.Length, suspect.Head, suspect.Tail))
                    suspects[i] = suspect;
                else
                    suspects.RemoveAt(i);
            }
        }

        // The ring only grows, so a slot seen once stays valid.
        private static Array ReadQueue(object queue, out int head, out int tail)
        {
            var type = queue.GetType();
            head = (int)type.GetField("m_headIndex", AnyMember).GetValue(queue);
            tail = (int)type.GetField("m_tailIndex", AnyMember).GetValue(queue);
            return (Array)type.GetField("m_array", AnyMember).GetValue(queue);
        }

        // The ring's length is a power of two: the mask gives the distance from head to the slot.
        private static bool IsOutside(int slot, int length, int head, int tail) =>
            ((slot - head) & (length - 1)) >= tail - head;

        // The continuation of an await holds an Action, whose target runs the state machine of the waiting method.
        private static string DescribeItem(object item)
        {
            string name = item.GetType().Name;
            if (!(item.GetType().GetField("m_action", AnyMember)?.GetValue(item) is Delegate action) || action.Target == null)
                return name;

            object target = action.Target;
            object machine = target.GetType().GetField("m_stateMachine", AnyMember)?.GetValue(target);
            return name + " of " + (machine ?? target).GetType().FullName;
        }
    }
}
