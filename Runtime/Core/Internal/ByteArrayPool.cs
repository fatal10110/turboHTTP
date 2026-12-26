#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Buffers;
using System.Threading;

namespace TurboHTTP.Core.Internal
{
    /// <summary>
    /// Diagnostics snapshot for <see cref="ByteArrayPool"/>.
    /// </summary>
    internal readonly struct ByteArrayPoolDiagnostics
    {
        /// <summary>Total number of <see cref="ByteArrayPool.Rent"/> calls since last reset.</summary>
        public readonly long RentCount;
        /// <summary>Total number of <see cref="ByteArrayPool.Return"/> calls since last reset.</summary>
        public readonly long ReturnCount;
        /// <summary>Total number of returns with <c>clearArray = true</c> since last reset.</summary>
        public readonly long ClearOnReturnCount;
        /// <summary>
        /// Total number of <see cref="ByteArrayPool.Abandon"/> calls since last reset: rented arrays
        /// deliberately left to the GC because abandoned I/O may still write into them.
        /// </summary>
        public readonly long AbandonCount;
        /// <summary>
        /// Number of arrays currently outstanding (RentCount - ReturnCount - AbandonCount). With nothing
        /// in flight and no connection holding buffers, a nonzero value is a missing return (#292).
        /// </summary>
        public readonly long ActiveCount;

        internal ByteArrayPoolDiagnostics(long rent, long ret, long clear, long abandon)
        {
            RentCount = rent;
            ReturnCount = ret;
            ClearOnReturnCount = clear;
            AbandonCount = abandon;
            ActiveCount = rent - ret - abandon;
        }

        public override string ToString() =>
            $"ByteArrayPool — Rent={RentCount}, Return={ReturnCount}, Abandon={AbandonCount}, Active={ActiveCount}, ClearOnReturn={ClearOnReturnCount}";
    }

    /// <summary>
    /// Static facade over <see cref="ArrayPool{T}"/> for byte arrays.
    /// Provides bounded, thread-safe byte array pooling with optional
    /// clear-on-return for security-sensitive buffers.
    /// </summary>
    /// <remarks>
    /// Every runtime byte-array rent and return goes through this class (#292), so
    /// <see cref="ByteArrayPoolDiagnostics.ActiveCount"/> is the leak oracle the soak harness checks.
    /// An array rented here must be returned here (or passed to <see cref="Abandon"/>), never to
    /// <c>ArrayPool&lt;byte&gt;.Shared</c> directly, or the count drifts. The counters cost one
    /// <see cref="Interlocked"/> increment per call and allocate nothing.
    /// </remarks>
    internal static partial class ByteArrayPool
    {
        private static readonly ArrayPool<byte> Pool = ArrayPool<byte>.Shared;

        private static long _rentCount;
        private static long _returnCount;
        private static long _clearOnReturnCount;
        private static long _abandonCount;

        /// <summary>
        /// Rent a byte array of at least the specified length.
        /// The returned array may be larger than requested.
        /// Contents are NOT guaranteed to be zeroed.
        /// A request of length 0 returns <see cref="Array.Empty{T}"/> and should not
        /// be returned to the pool.
        /// </summary>
        /// <param name="minimumLength">Minimum required length. Must be non-negative.</param>
        /// <returns>A pooled or newly allocated byte array.</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="minimumLength"/> is negative.</exception>
        public static byte[] Rent(int minimumLength)
        {
            if (minimumLength < 0)
                throw new ArgumentOutOfRangeException(nameof(minimumLength), minimumLength, "Must be non-negative.");

            if (minimumLength == 0)
                return Array.Empty<byte>();

            long rentNumber = Interlocked.Increment(ref _rentCount);
            byte[] array = Pool.Rent(minimumLength);
            OnRented(array, rentNumber);
            return array;
        }

        /// <summary>
        /// Return a byte array to the pool.
        /// </summary>
        /// <param name="array">The array to return. Null arrays are silently ignored.</param>
        /// <param name="clearArray">If true, the array is zeroed before returning to the pool.
        /// Use this for buffers that contained sensitive data (tokens, credentials, etc.).</param>
        public static void Return(byte[] array, bool clearArray = false)
        {
            if (array == null || array.Length == 0)
                return;

            Interlocked.Increment(ref _returnCount);
            if (clearArray)
                Interlocked.Increment(ref _clearOnReturnCount);

            // Before the pool has it: the next renter may get the same array at once.
            OnReleased(array);
            Pool.Return(array, clearArray);
        }

        /// <summary>
        /// Records that a rented array is deliberately not returned: abandoned I/O (a cancelled read, a
        /// socket operation that never completed) may still write into it, so it goes to the GC instead
        /// of the shared pool. Nothing is returned to the pool; only the outstanding count drops.
        /// </summary>
        /// <param name="array">The rented array. Null and zero-length arrays are ignored.</param>
        public static void Abandon(byte[] array)
        {
            if (array == null || array.Length == 0)
                return;

            Interlocked.Increment(ref _abandonCount);
            OnReleased(array);
        }

        // Rent-site recording of test builds (ByteArrayPool.RentSites.cs). A build without UNITY_INCLUDE_TESTS has no
        // implementation, so the compiler removes these calls.
        static partial void OnRented(byte[] array, long rentNumber);
        static partial void OnReleased(byte[] array);
        static partial void OnCountersPartlyRead();

        /// <summary>
        /// Returns a diagnostics snapshot of this pool's activity counters, taken as a group: the rent count was read
        /// while neither the return nor the abandon count changed. Reading the rents first and the returns later
        /// counted an array that was rented and returned in between as a return only, so
        /// <see cref="ByteArrayPoolDiagnostics.ActiveCount"/> could be one too low, and a leak check that takes such a
        /// baseline would report an array nobody holds.
        /// </summary>
        public static ByteArrayPoolDiagnostics GetDiagnostics()
        {
            while (true)
            {
                // The counters only grow (ResetDiagnostics is for isolated use), so equal reads mean no change between.
                long returned = Interlocked.Read(ref _returnCount);
                long abandoned = Interlocked.Read(ref _abandonCount);
                long rented = Interlocked.Read(ref _rentCount);
                OnCountersPartlyRead();
                long cleared = Interlocked.Read(ref _clearOnReturnCount);
                if (returned == Interlocked.Read(ref _returnCount) && abandoned == Interlocked.Read(ref _abandonCount))
                    return new ByteArrayPoolDiagnostics(rented, returned, cleared, abandoned);
            }
        }

        /// <summary>
        /// Resets all diagnostic counters to zero.
        /// Use for benchmark or test isolation only.
        /// </summary>
        public static void ResetDiagnostics()
        {
            Interlocked.Exchange(ref _rentCount, 0);
            Interlocked.Exchange(ref _returnCount, 0);
            Interlocked.Exchange(ref _clearOnReturnCount, 0);
            Interlocked.Exchange(ref _abandonCount, 0);
        }
    }
}
