namespace TurboHTTP.Transport.Internal
{
    /// <summary>
    /// ASCII lower case, never by culture or Unicode case: field names are tokens (RFC 9110 Section 5.1) and
    /// host names compare case-insensitively in ASCII only (RFC 4343).
    /// </summary>
    internal static class AsciiLower
    {
        internal static char Fold(char c) => c >= 'A' && c <= 'Z' ? (char)(c | 0x20) : c;

        /// <summary><paramref name="value"/> itself when it has no A-Z (or is null), else a new string.</summary>
        internal static string Fold(string value)
        {
            return IsFolded(value)
                ? value
                : string.Create(value.Length, value, static (destination, source) =>
                {
                    for (int i = 0; i < source.Length; i++)
                        destination[i] = Fold(source[i]);
                });
        }

        /// <summary>True when <paramref name="value"/> has no A-Z.</summary>
        internal static bool IsFolded(string value)
        {
            if (value == null)
                return true;

            for (int i = 0; i < value.Length; i++)
            {
                if (value[i] >= 'A' && value[i] <= 'Z')
                    return false;
            }

            return true;
        }
    }
}
