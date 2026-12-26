#if UNITY_INCLUDE_TESTS
#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace TurboHTTP.Core.Internal
{
    /// <summary>
    /// Test builds only (#1719): who rented the arrays that are still outstanding. A release player has neither this
    /// file nor the calls into it. Off until <see cref="StartRecordingRents"/>, because each record captures a
    /// stack trace; the Editor also defines UNITY_INCLUDE_TESTS.
    /// </summary>
    internal static partial class ByteArrayPool
    {
        /// <summary>
        /// One outstanding array: its rent number (the rent count after its rent), size, thread, stack, and the
        /// <see cref="RentScope"/> of the execution flow that rented it.
        /// </summary>
        internal sealed class RentRecord
        {
            internal readonly long RentNumber;
            internal readonly int Length;
            internal readonly int ThreadId;
            internal readonly StackTrace Site;
            internal readonly string Scope;

            internal RentRecord(long rentNumber, int length, int threadId, StackTrace site, string scope)
            {
                RentNumber = rentNumber;
                Length = length;
                ThreadId = threadId;
                Site = site;
                Scope = scope;
            }
        }

        private sealed class ReferenceComparer : IEqualityComparer<byte[]>
        {
            public bool Equals(byte[] x, byte[] y) => ReferenceEquals(x, y);
            public int GetHashCode(byte[] obj) => RuntimeHelpers.GetHashCode(obj);
        }

        // The recording in use, null while off. Each renter adds and each releaser removes its own array; an array
        // has one owner at a time, so its entry has one writer at a time.
        private static ConcurrentDictionary<byte[], RentRecord> s_rentRecords;

        // Flows with the execution context into tasks, timers and socket callbacks.
        private static readonly AsyncLocal<string> s_rentScope = new AsyncLocal<string>();

        /// <summary>
        /// Names the current execution flow and everything it starts from now on (a test's name), so a record tells
        /// this test's rent from one that an earlier test's background work made meanwhile. Null: unnamed.
        /// </summary>
        internal static string RentScope
        {
            get => s_rentScope.Value;
            set => s_rentScope.Value = value;
        }

        /// <summary>Tests: runs once inside the next <see cref="GetDiagnostics"/>, between two counter reads.</summary>
        internal static Action TestHookCountersPartlyRead;

        /// <summary>Starts a new, empty recording. Call it before the counter snapshot the records are compared with.</summary>
        internal static void StartRecordingRents() =>
            Volatile.Write(ref s_rentRecords, new ConcurrentDictionary<byte[], RentRecord>(new ReferenceComparer()));

        /// <summary>Stops recording and drops the records (they keep their arrays reachable).</summary>
        internal static void StopRecordingRents() => Volatile.Write(ref s_rentRecords, null);

        /// <summary>
        /// The recorded arrays that are outstanding and whose rent number is above <paramref name="rentCount"/>, oldest
        /// first; null when no recording runs.
        /// </summary>
        internal static List<RentRecord> GetOutstandingRentsAfter(long rentCount)
        {
            var records = Volatile.Read(ref s_rentRecords);
            if (records == null)
                return null;

            var outstanding = new List<RentRecord>();
            foreach (var entry in records)
            {
                if (entry.Value.RentNumber > rentCount)
                    outstanding.Add(entry.Value);
            }

            outstanding.Sort((left, right) => left.RentNumber.CompareTo(right.RentNumber));
            return outstanding;
        }

        static partial void OnRented(byte[] array, long rentNumber)
        {
            var records = Volatile.Read(ref s_rentRecords);
            if (records == null)
                return;

            // No frames are skipped: optimized code may inline this method or Rent into its caller, and a fixed count
            // then drops the rent site itself. The ByteArrayPool lines at the top are the price. No file names: they
            // cost much more, and a player has none.
            records[array] = new RentRecord(
                rentNumber, array.Length, Environment.CurrentManagedThreadId, new StackTrace(false), RentScope);
        }

        static partial void OnReleased(byte[] array) =>
            Volatile.Read(ref s_rentRecords)?.TryRemove(array, out _);

        static partial void OnCountersPartlyRead() =>
            Interlocked.Exchange(ref TestHookCountersPartlyRead, null)?.Invoke();
    }
}
#endif
