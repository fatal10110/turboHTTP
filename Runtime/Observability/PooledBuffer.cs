using System;
using System.Buffers;
using System.Threading;

#if TURBOHTTP_POOL_DIAGNOSTICS
using System.Diagnostics;
#endif

namespace TurboHTTP.Observability
{
    /// <summary>
    /// Wraps an <see cref="IMemoryOwner{T}"/> with a length-sliced view and guards against
    /// use-after-return.
    /// </summary>
    /// <remarks>
    /// <para>
    /// In every build the wrapper:
    /// </para>
    /// <list type="bullet">
    ///   <item>Throws <see cref="ObjectDisposedException"/> when <see cref="Memory"/> is read after <see cref="Dispose"/>.</item>
    ///   <item>Never exposes more than the requested length through <see cref="Memory"/>.</item>
    ///   <item>Treats a second <see cref="Dispose"/> as a no-op: only the first call returns the inner owner.</item>
    /// </list>
    /// <para>
    /// When the <c>TURBOHTTP_POOL_DIAGNOSTICS</c> scripting define is set, the wrapper also
    /// captures the allocation stack trace (added to the <see cref="ObjectDisposedException"/>
    /// message) and throws <see cref="InvalidOperationException"/> on a double <see cref="Dispose"/>.
    /// <c>DEBUG</c> alone (Editor and development builds) does not enable either, so the
    /// constructor captures no stack trace there.
    /// </para>
    /// <para>
    /// <b>Thread safety:</b> <see cref="Dispose"/> is safe to call from any thread.
    /// However, callers must ensure no in-flight operation holds a <see cref="Memory"/>
    /// reference when <see cref="Dispose"/> is called. This is especially important
    /// for cancellation-token-triggered disposal of in-flight async network reads.
    /// </para>
    /// </remarks>
    public sealed class PooledBuffer<T> : IMemoryOwner<T>
    {
        // _owner == null means disposed. Interlocked.Exchange ensures atomic
        // first-dispose-wins semantics across threads.
        private IMemoryOwner<T> _owner;
        private readonly int _length;

#if TURBOHTTP_POOL_DIAGNOSTICS
        private readonly string _allocationStack;
#endif

        /// <summary>
        /// Wraps <paramref name="owner"/> exposing exactly <paramref name="length"/> elements.
        /// </summary>
        /// <param name="owner">The underlying memory owner. Must not be null.</param>
        /// <param name="length">Logical length. Must be ≥ 0 and ≤ owner.Memory.Length.</param>
        public PooledBuffer(IMemoryOwner<T> owner, int length)
        {
            if (owner == null) throw new ArgumentNullException(nameof(owner));
            if (length < 0 || length > owner.Memory.Length)
                throw new ArgumentOutOfRangeException(nameof(length), length,
                    $"Length must be between 0 and the owner memory length ({owner.Memory.Length}).");

            _owner = owner;
            _length = length;

#if TURBOHTTP_POOL_DIAGNOSTICS
            // fNeedFileInfo: true provides file/line numbers in Editor and Mono builds.
            // Under IL2CPP (iOS/Android) file info may be absent even in development builds
            // because symbol data is stored in separate .sym files; method names are still
            // captured and are useful for diagnostics. This direct constructor call keeps
            // StackTrace through UnityLinker; no link.xml rule is needed (#1064).
            _allocationStack = new StackTrace(skipFrames: 1, fNeedFileInfo: true).ToString();
#endif
        }

        /// <summary>
        /// Returns the logically usable slice of the underlying memory.
        /// </summary>
        /// <exception cref="ObjectDisposedException">The buffer has been returned (<see cref="Dispose"/> was called).</exception>
        public Memory<T> Memory
        {
            get
            {
                var owner = Volatile.Read(ref _owner);
                if (owner == null)
                    ThrowDisposed();
                return owner.Memory.Slice(0, _length);
            }
        }

        /// <summary>
        /// Returns the underlying buffer to the pool.
        /// First-dispose-wins: concurrent calls are safe — only the first caller disposes
        /// the inner owner; subsequent calls are no-ops unless <c>TURBOHTTP_POOL_DIAGNOSTICS</c> is set.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// Thrown on a double return only when the <c>TURBOHTTP_POOL_DIAGNOSTICS</c> scripting define is set.
        /// </exception>
        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            if (owner == null)
            {
#if TURBOHTTP_POOL_DIAGNOSTICS
                throw new InvalidOperationException(
                    $"PooledBuffer<{typeof(T).Name}> was returned to the pool twice. " +
                    $"Allocation site:\n{_allocationStack}");
#else
                return;
#endif
            }

            owner.Dispose();
        }

        private void ThrowDisposed()
        {
#if TURBOHTTP_POOL_DIAGNOSTICS
            throw new ObjectDisposedException(
                nameof(PooledBuffer<T>),
                $"Buffer was already returned to the pool. Allocation site:\n{_allocationStack}");
#else
            throw new ObjectDisposedException(nameof(PooledBuffer<T>), "Buffer was already returned to the pool.");
#endif
        }
    }
}
