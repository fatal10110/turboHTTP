using System;

namespace TurboHTTP.Core.Internal
{
    /// <summary>
    /// A resource (a test's stream) that carries the settle bound of the operations abandoned on it, so a
    /// test reaches the <see cref="AbandonedSocketIo"/> entries production code creates without changing a
    /// process-wide value (#1957). No production stream carries a bound of its own; a wrapper forwards the
    /// one of its inner stream.
    /// </summary>
    internal interface IAbandonedIoSettleTimeout
    {
        /// <summary>The bound; null keeps <see cref="AbandonedSocketIo.SettleTimeout"/>.</summary>
        TimeSpan? SettleTimeout { get; }
    }
}
