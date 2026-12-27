using System;
using System.Globalization;

namespace TurboHTTP.Core.Internal
{
    /// <summary>
    /// The wire form of a URI host (RFC 3986 Section 3.2.2): an ASCII reg-name (an IDN in its
    /// A-label form, RFC 5890), an IPv4 address, or an IPv6 address in exactly one pair of square
    /// brackets without a zone id. The HTTP transport (<c>HttpAuthority</c>: Host, :authority,
    /// absolute-form, CONNECT, #46/#340) and the WebSocket handshake Host header and proxy CONNECT
    /// authority (#309) all build their host through it, so every stack sends the same bytes and
    /// rejects the same hosts. It lives in Core because the WebSocket core references only Core.
    /// Failures are reported as a message, never an exception type, so each caller keeps its own
    /// error model; no message contains the host.
    /// </summary>
    internal static class WireHost
    {
        internal const string EmptyHostMessage = "The request URI has an empty host and cannot be sent.";

        internal const string NoALabelMessage =
            "The request host has no valid ASCII (A-label) form and cannot be sent.";

        internal const string InvalidZoneMessage =
            "The IPv6 zone id of the request host is not 1-64 letters, digits, '-', '.', '_' or '~' and cannot be used.";

        internal const string InvalidHostMessage =
            "The request host is not a valid RFC 3986 host (an IP literal, or labels of 1-63 letters, " +
            "digits, '-' or '_' with at most 253 characters in total) and cannot be sent.";

        private const int MaxDnsNameLength = 253;
        private const int MaxDnsLabelLength = 63;

        private static readonly Func<Uri, string> ReadIdnHost = uri => uri.IdnHost;

        /// <summary>
        /// The wire form of <paramref name="uri"/>'s host (no port). Returns <see langword="false"/>
        /// with <paramref name="error"/> set when the host cannot be sent (see <see cref="TryFormat"/>,
        /// and <see cref="TryGetIdnHost(Uri, out string)"/> for a name without an A-label form).
        /// </summary>
        internal static bool TryFromUri(Uri uri, out string wireHost, out string error)
        {
            if (uri == null) throw new ArgumentNullException(nameof(uri));

            // Uri.Host keeps IPv6 brackets on .NET and drops the zone id; Uri.IdnHost is the
            // A-label form of a DNS name. Either form goes through TryFormat, which accepts the
            // bracketed and the bare IPv6 spelling (Mono/Unity has returned both).
            if (uri.HostNameType == UriHostNameType.IPv6)
                return TryFormat(uri.Host, out wireHost, out error);

            if (!TryGetIdnHost(uri, out var idnHost))
            {
                wireHost = null;
                error = NoALabelMessage;
                return false;
            }

            return TryFormat(idnHost, out wireHost, out error);
        }

        /// <summary>
        /// <see cref="Uri.IdnHost"/> of a DNS name; <see langword="false"/> when the runtime throws
        /// because the name has no A-label form.
        /// </summary>
        internal static bool TryGetIdnHost(Uri uri, out string idnHost)
        {
            return TryGetIdnHost(uri, ReadIdnHost, out idnHost);
        }

        /// <summary>
        /// <see cref="TryGetIdnHost(Uri, out string)"/> with the property read passed in, so a test
        /// can throw what another runtime throws.
        /// </summary>
        internal static bool TryGetIdnHost(Uri uri, Func<Uri, string> readIdnHost, out string idnHost)
        {
            try
            {
                idnHost = readIdnHost(uri);
                return true;
            }
            catch (UriFormatException)
            {
                // .NET and Unity Mono throw here for a name IDNA disallows (for example a Unicode
                // noncharacter, #319) instead of returning it Unicode: the same "no A-label form"
                // case TryFormat reports.
            }
            catch (IndexOutOfRangeException)
            {
                // Mono decodes an "xn--" label inside IdnHost and indexes out of range when the
                // punycode is malformed ("xn--1.com", #1709): no U-label maps to it, so it is not an
                // A-label (RFC 5890 Section 2.3.2.1). .NET returns such a name unchanged.
            }

            idnHost = null;
            return false;
        }

        /// <summary>
        /// The host proxy bypass matching, the cleartext policy, the connection pool and DNS see
        /// (#368, #378): the wire host of <paramref name="uri"/> (an IDN in A-label form, RFC 5890
        /// Section 2.3.2.1; lookups use the A-label, RFC 5891 Section 5; ASCII names and IPv4
        /// literals unchanged), but an IPv6 literal without brackets (RFC 3986 Section 3.2.2: the
        /// brackets belong to URI text; Unity Mono's <see cref="Uri.Host"/> already drops them, .NET
        /// keeps them) and without a zone id (RFC 6874 Section 2; only <see cref="ConnectHost"/> keeps
        /// it, #825). A host without a wire form (callers that have not validated it, such as a
        /// proxy address) falls back to <see cref="Uri.Host"/>.
        /// </summary>
        internal static string LookupHost(Uri uri)
        {
            if (uri == null) throw new ArgumentNullException(nameof(uri));

            if (uri.HostNameType == UriHostNameType.IPv6)
                return WithoutZone(StripBrackets(uri.Host));

            return TryFromUri(uri, out var wireHost, out _) ? wireHost : uri.Host;
        }

        /// <summary>
        /// <see cref="LookupHost(Uri)"/> for a caller that already has <paramref name="uri"/>'s
        /// validated wire host (<see cref="TryFromUri"/>), without computing it again.
        /// </summary>
        internal static string LookupHost(Uri uri, string wireHost)
        {
            if (uri == null) throw new ArgumentNullException(nameof(uri));

            return uri.HostNameType == UriHostNameType.IPv6 ? WithoutZone(StripBrackets(uri.Host)) : wireHost;
        }

        /// <summary>
        /// The host a direct connection resolves and dials (#825): <paramref name="lookupHost"/>
        /// (<see cref="LookupHost(Uri, string)"/>), plus the zone id of a scoped IPv6 literal as an
        /// interface index (RFC 6874 Section 2: <c>http://[fe80::1%25en0]/</c> dials <c>fe80::1%4</c>
        /// where en0 is interface 4), which <c>Dns.GetHostAddressesAsync</c> parses into the address's
        /// scope id. The zone is local to this host: the wire host (Host, :authority, CONNECT), the TLS
        /// reference identity, the cleartext policy and proxy bypass matching never see it. A zone that
        /// is not 1-64 RFC 3986 unreserved characters, or names no interface
        /// (<see cref="InterfaceZone"/>), returns <see langword="null"/> with <paramref name="error"/>
        /// set; the address is never dialled without the zone it was given.
        /// </summary>
        internal static string ConnectHost(Uri uri, string lookupHost, out string error)
        {
            if (uri == null) throw new ArgumentNullException(nameof(uri));

            error = null;

            if (uri.HostNameType != UriHostNameType.IPv6 || string.IsNullOrEmpty(lookupHost))
                return lookupHost;

            // .NET keeps the zone only in DnsSafeHost (still percent-encoded: "fe80::1%25en0"); Unity
            // Mono's Uri has differed from .NET before, so Host is the fallback.
            var zone = ZoneIdOf(uri.DnsSafeHost) ?? ZoneIdOf(uri.Host);
            if (zone == null)
                return lookupHost;

            if (!IsValidZoneId(zone))
            {
                error = InvalidZoneMessage;
                return null;
            }

            return InterfaceZone.TryGetIndex(zone, out var index, out error) ? lookupHost + "%" + index : null;
        }

        /// <summary>
        /// An IPv6 literal (a host containing ':') without its zone id: <c>"fe80::1%en0"</c> becomes
        /// <c>"fe80::1"</c>; anything else unchanged.
        /// </summary>
        internal static string WithoutZone(string host)
        {
            if (host == null || host.IndexOf(':') < 0)
                return host;

            int zone = host.IndexOf('%');
            return zone < 0 ? host : host.Substring(0, zone);
        }

        private const int MaxZoneIdLength = 64;

        // The decoded, unchecked zone id of a host string as Uri returns it, with or without brackets, or null
        // when it has none.
        // RFC 6874 Section 2 writes the delimiter "%25"; Section 4 lets a parser accept a bare '%'.
        private static string ZoneIdOf(string host)
        {
            if (host == null || host.IndexOf(':') < 0)
                return null;

            int percent = host.IndexOf('%');
            if (percent < 0)
                return null;

            int end = host[host.Length - 1] == ']' ? host.Length - 1 : host.Length;
            if (string.CompareOrdinal(host, percent, "%25", 0, 3) == 0)
            {
                // "%25" is the delimiter (RFC 6874 Section 2, ZoneID = 1*(...)): nothing after it is no zone,
                // never the zone "25". Section 4's bare-'%' leniency covers only a '%' without two hex digits.
                if (percent + 3 >= end)
                    return null;

                var encoded = host.Substring(percent + 3, end - percent - 3);
                try
                {
                    return Uri.UnescapeDataString(encoded);
                }
                catch (UriFormatException)
                {
                    // Still has its '%', so it is no valid zone id.
                    return encoded;
                }
            }

            return percent + 1 < end ? host.Substring(percent + 1, end - percent - 1) : null;
        }

        private static bool IsValidZoneId(string zone)
        {
            if (zone.Length == 0 || zone.Length > MaxZoneIdLength)
                return false;

            foreach (var c in zone)
            {
                bool unreserved = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') ||
                                  c == '-' || c == '.' || c == '_' || c == '~';
                if (!unreserved)
                    return false;
            }

            return true;
        }

        /// <summary>
        /// A non-ASCII name in A-label form (RFC 5890 Section 2.3.2.1); anything else (ASCII, or a
        /// name without a valid A-label form, which then matches only its own spelling) unchanged.
        /// Used to compare user-written host rules with <c>LookupHost</c>. Allocation-free
        /// for ASCII input.
        /// </summary>
        internal static string ToALabel(string name)
        {
            if (string.IsNullOrEmpty(name) || IsAscii(name))
                return name;

            return TryFormat(name, out var aLabel, out _) ? aLabel : name;
        }

        /// <summary>The host without one pair of enclosing IPv6 brackets; anything else unchanged.</summary>
        internal static string StripBrackets(string host)
        {
            return host != null && host.Length > 2 && host[0] == '[' && host[host.Length - 1] == ']'
                ? host.Substring(1, host.Length - 2)
                : host;
        }

        /// <summary>
        /// The wire form of a host string as <see cref="Uri.Host"/> or <see cref="Uri.IdnHost"/>
        /// returns it: an IPv6 literal in one pair of brackets without a zone id
        /// (<c>"::1"</c>, <c>"[::1]"</c> and <c>"fe80::1%eth0"</c> become <c>"[::1]"</c> /
        /// <c>"[fe80::1]"</c>), a non-ASCII DNS name in A-label form, anything else unchanged.
        /// Returns <see langword="false"/> with <paramref name="error"/> set when the host cannot be
        /// sent: it is empty (RFC 9110 Sections 4.2.1 and 4.2.2; Unity Mono parses some
        /// IDNA-invalid names as an empty host, #340), a non-ASCII name has no valid A-label form
        /// (for example a label longer than 63 characters, RFC 5890 Section 2.3.2.1), or the ASCII
        /// form is not an RFC 3986 host (see <see cref="IsDnsName"/>).
        /// </summary>
        internal static bool TryFormat(string host, out string wireHost, out string error)
        {
            wireHost = null;
            if (string.IsNullOrEmpty(host))
            {
                error = EmptyHostMessage;
                return false;
            }

            bool bracketed = host.Length > 2 && host[0] == '[' && host[host.Length - 1] == ']';
            var bare = bracketed ? host.Substring(1, host.Length - 2) : host;

            // A reg-name or IPv4 address never contains ':'; an IPv6 literal always does.
            if (bare.IndexOf(':') >= 0)
            {
                // RFC 3986 IP-literal has no zone id; a zone is local to the sending host.
                int zone = bare.IndexOf('%');
                if (zone >= 0)
                    bare = bare.Substring(0, zone);
                if (!IsIPv6Characters(bare))
                {
                    error = InvalidHostMessage;
                    return false;
                }

                wireHost = "[" + bare + "]";
                error = null;
                return true;
            }

            // Brackets hold only an IP literal (RFC 3986 Section 3.2.2); IPvFuture is not supported.
            if (bracketed)
            {
                error = InvalidHostMessage;
                return false;
            }

            string ascii;
            if (IsAscii(bare))
            {
                ascii = bare;
            }
            else
            {
                try
                {
                    // Only reached when the runtime's IdnHost (or a caller-supplied host) is still
                    // Unicode. IdnMapping instances are not documented as thread-safe: one per call.
                    ascii = new IdnMapping().GetAscii(bare);
                }
                catch (ArgumentException)
                {
                    // Header validators accept Latin-1 values, so returning the Unicode name would
                    // put raw non-ASCII bytes on the wire.
                    error = NoALabelMessage;
                    return false;
                }
            }

            // IDNA2003 mapping (Uri.IdnHost, IdnMapping without UseStd3AsciiRules) can produce ASCII
            // that is not a host, for example "xn-- -dha.de" from a no-break space (#340); a field
            // validator accepts SP inside a value, so nothing later would catch it.
            if (!IsDnsName(ascii))
            {
                error = InvalidHostMessage;
                return false;
            }

            wireHost = ascii;
            error = null;
            return true;
        }

        /// <summary>
        /// An ASCII reg-name or IPv4 address as a DNS name (RFC 3986 Section 3.2.2, RFC 1035
        /// Section 2.3.4, RFC 5890 Section 2.3.2.1): labels of 1-63 letters, digits, '-' or '_'
        /// ('_' because resolvers accept it in host names), separated by '.', at most 253
        /// characters, optionally with one trailing '.' (an absolute name). Percent-encoding and
        /// the other RFC 3986 sub-delims are not DNS name characters and are rejected.
        /// </summary>
        private static bool IsDnsName(string value)
        {
            int length = value.Length;
            if (length > 0 && value[length - 1] == '.')
                length--;
            if (length == 0 || length > MaxDnsNameLength)
                return false;

            int labelLength = 0;
            for (int i = 0; i < length; i++)
            {
                char c = value[i];
                if (c == '.')
                {
                    if (labelLength == 0)
                        return false;
                    labelLength = 0;
                    continue;
                }

                bool allowed = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')
                               || c == '-' || c == '_';
                if (!allowed || ++labelLength > MaxDnsLabelLength)
                    return false;
            }

            return labelLength > 0;
        }

        // Uri has already parsed the address; this only keeps anything that is not an IPv6
        // address character (hex digits, ':' and '.' for an embedded IPv4) off the wire.
        private static bool IsIPv6Characters(string value)
        {
            if (value.Length == 0)
                return false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                bool allowed = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')
                               || c == ':' || c == '.';
                if (!allowed)
                    return false;
            }

            return true;
        }

        /// <summary>True when every character of <paramref name="value"/> is ASCII.</summary>
        internal static bool IsAscii(string value)
        {
            for (int i = 0; i < value.Length; i++)
            {
                if (value[i] > 0x7F)
                    return false;
            }

            return true;
        }
    }
}
