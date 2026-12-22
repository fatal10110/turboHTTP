using System;
using System.Buffers;
using System.Threading;

namespace TurboHTTP.Core
{
    /// <summary>
    /// Ownership-carrying buffered response body detached from an <see cref="IResponseBodySource"/>.
    /// </summary>
    /// <remarks>
    /// The optional owner passed to the constructors is transferred to the eventual
    /// <see cref="UHttpResponse"/> and is disposed when that response is disposed. A response that is
    /// finalized without being disposed never disposes the owner: the detached body may still be read
    /// through a copied-out <see cref="UHttpResponse.Body"/>, so the owner and its buffers are left to
    /// the garbage collector.
    /// Once <see cref="IResponseBodySource.TryDetachBufferedBody"/> returned <c>true</c>, exactly one party
    /// releases the body: hand it on (as the <c>out</c> value of a wrapping source, or as the owner of a new
    /// <see cref="DetachedBufferedBody"/> over other bytes), or call <see cref="Dispose"/>. After handing it on,
    /// neither read it nor dispose it.
    /// Owner transfer state is shared through a reference-type token so defensive copies of this
    /// value remain safe even when methods are invoked through readonly fields or interface flows.
    /// </remarks>
    public readonly struct DetachedBufferedBody : IDisposable
    {
        private readonly ReadOnlyMemory<byte> _memory;
        private readonly ReadOnlySequence<byte> _sequence;
        private readonly OwnershipState _ownerState;
        private readonly bool _hasSequence;

        /// <summary>Wraps a contiguous buffered body.</summary>
        /// <param name="body">The body bytes; they stay valid until the owner is disposed.</param>
        /// <param name="owner">Optional owner of the memory behind <paramref name="body"/>; disposed with the response that adopts this body.</param>
        public DetachedBufferedBody(ReadOnlyMemory<byte> body, IDisposable owner = null)
        {
            _memory = body;
            _sequence = default;
            _ownerState = owner != null ? new OwnershipState(owner) : null;
            _hasSequence = false;
        }

        /// <summary>Wraps a segmented buffered body.</summary>
        /// <param name="body">The body segments; they stay valid until the owner is disposed.</param>
        /// <param name="owner">Optional owner of the memory behind <paramref name="body"/>; disposed with the response that adopts this body.</param>
        public DetachedBufferedBody(ReadOnlySequence<byte> body, IDisposable owner = null)
        {
            _memory = default;
            _sequence = body;
            _ownerState = owner != null ? new OwnershipState(owner) : null;
            _hasSequence = true;
        }

        /// <summary>The body bytes. Valid until <see cref="Dispose"/>, or until the response that adopted this
        /// body is disposed.</summary>
        /// <remarks>Reading it while another thread disposes the body is a caller bug: the memory may already
        /// belong to someone else.</remarks>
        public ReadOnlySequence<byte> Sequence =>
            _hasSequence
                ? _sequence
                : (_memory.IsEmpty ? ReadOnlySequence<byte>.Empty : new ReadOnlySequence<byte>(_memory));

        internal IDisposable DetachOwner()
        {
            return _ownerState?.DetachOwner();
        }

        /// <summary>Releases the memory behind the body. Runs once, whichever copy of this value it is called on.
        /// Call it only when the body is not handed on.</summary>
        /// <remarks>Safe to call from several threads: one call releases the memory, the others do nothing. A body
        /// without an owner has nothing to release.</remarks>
        public void Dispose()
        {
            _ownerState?.DisposeOwner();
        }

        // The name first-party code still uses for Dispose() (#76).
        internal void DisposeOwnedResources()
        {
            Dispose();
        }

        private sealed class OwnershipState
        {
            private object _owner;

            public OwnershipState(IDisposable owner)
            {
                _owner = owner ?? throw new ArgumentNullException(nameof(owner));
            }

            public IDisposable DetachOwner()
            {
                return Interlocked.Exchange(ref _owner, null) as IDisposable;
            }

            public void DisposeOwner()
            {
                (Interlocked.Exchange(ref _owner, null) as IDisposable)?.Dispose();
            }
        }
    }
}
