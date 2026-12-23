using TurboHTTP.Core.Internal;

namespace TurboHTTP.Transport.Internal
{
    /// <summary>
    /// <see cref="ByteArrayPool"/> for the TLS backend assemblies, which see Transport's internals but not
    /// Core's (#909). Same rules and the same counters: every array rented here is returned or abandoned here,
    /// exactly once.
    /// </summary>
    internal static class TransportBufferPool
    {
        /// <inheritdoc cref="ByteArrayPool.Rent(int)"/>
        internal static byte[] Rent(int minimumLength) => ByteArrayPool.Rent(minimumLength);

        /// <inheritdoc cref="ByteArrayPool.Return(byte[], bool)"/>
        internal static void Return(byte[] array, bool clearArray) => ByteArrayPool.Return(array, clearArray);

        /// <inheritdoc cref="ByteArrayPool.Abandon(byte[])"/>
        internal static void Abandon(byte[] array) => ByteArrayPool.Abandon(array);
    }
}
