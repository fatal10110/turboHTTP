#if NETCOREAPP
using System;
using System.Threading;

namespace TurboHTTP.Tests
{
    /// <summary>
    /// A thread that allocates without a pause until disposed, outside every flow: the foreign work of a test host,
    /// for tests that an allocation gate ignores it (#1854).
    /// </summary>
    internal sealed class AllocatingThread : IDisposable
    {
        private const int BlockBytes = 1024;
        private readonly Thread _thread;
        private byte[] _last;
        private long _allocated;
        private int _stopped;

        internal AllocatingThread()
        {
            _thread = new Thread(Allocate) { IsBackground = true, Name = "foreign allocations" };
            // Without the creator's execution context, so it never counts as part of a measured flow.
            _thread.UnsafeStart();
        }

        /// <summary>Returns once the thread allocated at least <paramref name="bytes"/> more.</summary>
        internal void WaitForBurst(long bytes)
        {
            long target = Volatile.Read(ref _allocated) + bytes;
            var spin = new SpinWait();
            while (Volatile.Read(ref _allocated) < target)
                spin.SpinOnce();
        }

        public void Dispose()
        {
            Volatile.Write(ref _stopped, 1);
            _thread.Join();
        }

        private void Allocate()
        {
            while (Volatile.Read(ref _stopped) == 0)
            {
                Volatile.Write(ref _last, new byte[BlockBytes]);
                Volatile.Write(ref _allocated, _allocated + BlockBytes);
            }
        }
    }
}
#endif
