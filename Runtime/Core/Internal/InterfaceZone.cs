using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace TurboHTTP.Core.Internal
{
    /// <summary>
    /// Turns the zone id of a scoped IPv6 literal into the interface index a socket needs (#825). RFC 4007
    /// Section 11.2 lets a zone id be an interface name (<c>eth0</c>, <c>wlan0</c>) as well as a number, but
    /// Mono's <c>IPAddress</c> parser reads every name as scope 0, and the connect then fails with EINVAL.
    /// <para>
    /// The lookup is libc's <c>if_nametoindex</c>. <c>NetworkInterface</c> is no alternative: Mono's
    /// <c>GetIPv6Properties</c>, the only source of the IPv6 index, is not implemented on Unix.
    /// </para>
    /// Nothing is cached: an index changes when an interface goes away and comes back.
    /// </summary>
    internal static class InterfaceZone
    {
        // IFNAMSIZ is 16 with the terminator on Linux, Android and Apple platforms. Bionic truncates a longer
        // name, which could then match another interface.
        private const int MaxInterfaceNameLength = 15;

        private static readonly Func<string, uint> SystemLookup = SystemIndexOf;

        private static Func<string, uint> s_lookup = SystemLookup;

        /// <summary>
        /// The name lookup: the index of an interface, or 0 when there is none. Tests replace it and restore
        /// it by setting <see langword="null"/>.
        /// </summary>
        internal static Func<string, uint> Lookup
        {
            get => Volatile.Read(ref s_lookup);
            set => Volatile.Write(ref s_lookup, value ?? SystemLookup);
        }

        /// <summary>
        /// The numeric form of <paramref name="zone"/>, which the caller has checked to be RFC 3986
        /// unreserved characters. A number is returned as given, without a lookup. Returns
        /// <see langword="false"/> with <paramref name="error"/> set, naming the zone but not the address, when
        /// no interface has that name.
        /// </summary>
        internal static bool TryGetIndex(string zone, out string index, out string error)
        {
            error = null;
            if (uint.TryParse(zone, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            {
                index = zone;
                return true;
            }

            uint found = zone.Length <= MaxInterfaceNameLength ? Lookup(zone) : 0;
            if (found != 0)
            {
                index = found.ToString(CultureInfo.InvariantCulture);
                return true;
            }

            index = null;
            error = "The IPv6 zone id '" + zone + "' could not be resolved to a network interface. Use the name of an " +
                    "interface of this device, or its number (on Windows only the number).";
            return false;
        }

        /// <summary>The operating system's index of the interface <paramref name="name"/>; 0 when it has none or cannot tell.</summary>
        internal static uint SystemIndexOf(string name)
        {
            // Windows has no libc, and looking for one would search the application's directories.
            if (Path.DirectorySeparatorChar != '/')
                return 0;

            try
            {
                return NativeLibc.IfNameToIndex(name);
            }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException)
            {
                // Glibc's "libc.so" is a linker script, present only with the development files: use the versioned name.
            }

            try
            {
                return NativeLibc.IfNameToIndexGlibc(name);
            }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException)
            {
                return 0;
            }
        }

        private static class NativeLibc
        {
            // The declaration Unity's own System.dll uses (UnixNetworkInterfaceAPI).
            [DllImport("libc", EntryPoint = "if_nametoindex")]
            internal static extern uint IfNameToIndex(string name);

            [DllImport("libc.so.6", EntryPoint = "if_nametoindex")]
            internal static extern uint IfNameToIndexGlibc(string name);
        }
    }
}
