using System;

namespace TurboHTTP.Core.Internal
{
    /// <summary>
    /// The one same-origin comparison (RFC 6454 Section 5, used by RFC 9110 Section 15.4 for
    /// redirects) shared by redirect, auth and cache (#800): scheme and host compare
    /// case-insensitively, the port compares by value with the scheme's default filled in by
    /// <see cref="Uri.Port"/>. User information, path, query and fragment are not part of the
    /// origin.
    /// </summary>
    internal static class HttpOrigin
    {
        /// <summary>
        /// True when both URIs are absolute and share scheme, host and port. A null or relative
        /// URI has no origin, so it is never the same origin as anything: credential-carrying
        /// callers then treat the target as cross-origin.
        /// </summary>
        internal static bool IsSameOrigin(Uri a, Uri b)
        {
            if (a == null || b == null || !a.IsAbsoluteUri || !b.IsAbsoluteUri)
                return false;

            return string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase) &&
                   a.Port == b.Port;
        }
    }
}
