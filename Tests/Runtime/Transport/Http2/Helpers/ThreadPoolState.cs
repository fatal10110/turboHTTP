using System;
using System.Reflection;
using System.Text;
using System.Threading;

namespace TurboHTTP.Tests.Transport.Http2.Helpers
{
    /// <summary>
    /// The state of the thread pool, for the message of a failed leak check (#1719). On the class library of Unity's
    /// Mono and IL2CPP it also looks for lost work: each worker has a queue of its own, a ring between a head and a
    /// tail index, and both its owner and the workers that steal from it look only between the two. An item outside
    /// them never runs, and an <c>await</c> whose continuation it is never resumes. "None" does not prove that nothing
    /// was lost: a later item may have taken the slot. .NET has other queues, and a stripped player may lack the
    /// fields: then the line says that it cannot tell.
    /// </summary>
    internal static class ThreadPoolState
    {
        private const BindingFlags AnyMember =
            BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        internal static string Describe()
        {
            ThreadPool.GetMinThreads(out int minimum, out _);
            ThreadPool.GetMaxThreads(out int maximum, out _);
            ThreadPool.GetAvailableThreads(out int available, out _);
            return $"thread pool: busy workers={maximum - available}, minimum={minimum}, maximum={maximum}, "
                + $"processors={Environment.ProcessorCount}; {DescribeWorkerQueues()}";
        }

        private static string DescribeWorkerQueues()
        {
            try
            {
                var type = typeof(ThreadPool).Assembly.GetType("System.Threading.ThreadPoolWorkQueue");
                object all = type?.GetField("allThreadQueues", AnyMember)?.GetValue(null);
                if (!(all?.GetType().GetField("m_array", AnyMember)?.GetValue(all) is Array queues))
                    return "worker queues: not readable on this runtime";

                var text = new StringBuilder();
                int count = 0;
                int waiting = 0;
                foreach (object queue in queues)
                {
                    if (queue == null)
                        continue;
                    count++;
                    waiting += AppendLostItems(text, queue, out int lost) + lost;
                }

                return $"worker queues={count}, items in them={waiting}, items no worker can see: "
                    + (text.Length == 0 ? "none" : text.ToString());
            }
            catch (Exception ex)
            {
                // A diagnostic must not replace the failure it describes.
                return "worker queues: not readable (" + ex.GetType().Name + ")";
            }
        }

        /// <summary>Appends the items of one worker's queue outside its indexes; returns how many are inside.</summary>
        internal static int AppendLostItems(StringBuilder text, object queue, out int lost)
        {
            var type = queue.GetType();
            var items = (Array)type.GetField("m_array", AnyMember).GetValue(queue);
            int head = (int)type.GetField("m_headIndex", AnyMember).GetValue(queue);
            int tail = (int)type.GetField("m_tailIndex", AnyMember).GetValue(queue);
            int inside = 0;
            lost = 0;
            for (int slot = 0; slot < items.Length; slot++)
            {
                object item = items.GetValue(slot);
                if (item == null)
                    continue;

                // The ring's length is a power of two: the first index at or after head that maps to this slot.
                int index = head + ((slot - head) & (items.Length - 1));
                if (index < tail)
                {
                    inside++;
                    continue;
                }

                lost++;
                text.Append(text.Length == 0 ? "" : "; ").Append(DescribeItem(item))
                    .Append(" (slot ").Append(slot).Append(", head ").Append(head).Append(", tail ").Append(tail).Append(')');
            }

            return inside;
        }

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
