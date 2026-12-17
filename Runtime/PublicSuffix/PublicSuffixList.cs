using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;

namespace TurboHTTP.PublicSuffix
{
    /// <summary>
    /// The Public Suffix List rules (https://publicsuffix.org/list/) and the "is this domain a public
    /// suffix" check the cookie jar needs (#772). Immutable after construction, so lookups are
    /// thread-safe and take no lock.
    /// </summary>
    /// <remarks>
    /// Matching follows the list's algorithm (https://github.com/publicsuffix/list/wiki/Format): a
    /// domain is a public suffix when the public suffix the prevailing rule yields is the domain
    /// itself. Rules are held in A-label form (RFC 5890), the form the jar compares hosts in (RFC 6265
    /// section 5.1.2). Storage is one string with every rule followed by <c>'\n'</c> and three sorted
    /// offset arrays (plain, wildcard and exception rules), searched without allocating.
    /// </remarks>
    internal sealed class PublicSuffixList
    {
        private static readonly Lazy<PublicSuffixList> Bundled =
            new Lazy<PublicSuffixList>(LoadBundled, LazyThreadSafetyMode.ExecutionAndPublication);

        private readonly string _text;
        private readonly int[] _rules;
        private readonly int[] _wildcardParents;
        private readonly int[] _exceptions;

        private PublicSuffixList(string text, int[] rules, int[] wildcardParents, int[] exceptions)
        {
            _text = text;
            _rules = rules;
            _wildcardParents = wildcardParents;
            _exceptions = exceptions;
        }

        /// <summary>Whether the bundled list has been decoded (it is decoded on first use).</summary>
        internal static bool IsBundledLoaded => Bundled.IsValueCreated;

        /// <summary>Number of rules held (plain, wildcard and exception).</summary>
        internal int RuleCount => _rules.Length + _wildcardParents.Length + _exceptions.Length;

        /// <summary>
        /// <see cref="IsPublicSuffix"/> on the bundled list (<see cref="PublicSuffixListData"/>),
        /// decoding it on the first call. Thread-safe.
        /// </summary>
        internal static bool IsBundledPublicSuffix(string domain)
        {
            return Bundled.Value.IsPublicSuffix(domain);
        }

        /// <summary>Decodes <see cref="PublicSuffixListData.CompressedRules"/>.</summary>
        internal static PublicSuffixList LoadBundled()
        {
            byte[] compressed = Convert.FromBase64String(PublicSuffixListData.CompressedRules);
            byte[] rules = new byte[PublicSuffixListData.UncompressedLength];
            int read = 0;
            using (var input = new MemoryStream(compressed, writable: false))
            using (var inflater = new DeflateStream(input, CompressionMode.Decompress))
            {
                // The length is a build-time constant, so the output is bounded by it.
                while (read < rules.Length)
                {
                    int n = inflater.Read(rules, read, rules.Length - read);
                    if (n == 0)
                        break;

                    read += n;
                }
            }

            if (read != rules.Length)
                throw new InvalidDataException("The bundled Public Suffix List is truncated.");

            return Parse(Encoding.UTF8.GetString(rules, 0, read));
        }

        /// <summary>
        /// Builds a list from rules in the list's format with comments already removed: one rule per
        /// line, <c>*.</c> marking a wildcard rule and <c>!</c> an exception rule. Unicode rules are
        /// converted to A-labels; a rule IDNA rejects, or one with another wildcard, is skipped.
        /// </summary>
        internal static PublicSuffixList Parse(string rulesText)
        {
            if (rulesText == null)
                throw new ArgumentNullException(nameof(rulesText));

            var text = new StringBuilder(rulesText.Length + 1024);
            var rules = new List<int>(16384);
            var wildcardParents = new List<int>(256);
            var exceptions = new List<int>(64);
            IdnMapping idn = null;

            int lineStart = 0;
            while (lineStart < rulesText.Length)
            {
                int lineEnd = rulesText.IndexOf('\n', lineStart);
                if (lineEnd < 0)
                    lineEnd = rulesText.Length;

                string rule = rulesText.Substring(lineStart, lineEnd - lineStart).Trim();
                lineStart = lineEnd + 1;
                if (rule.Length == 0 || rule.StartsWith("//", StringComparison.Ordinal))
                    continue;

                List<int> target = rules;
                if (rule[0] == '!')
                {
                    target = exceptions;
                    rule = rule.Substring(1);
                }
                else if (rule.StartsWith("*.", StringComparison.Ordinal))
                {
                    target = wildcardParents;
                    rule = rule.Substring(2);
                }

                if (!TryToALabels(rule, ref idn, out var ascii))
                    continue;

                target.Add(text.Length);
                text.Append(ascii).Append('\n');
            }

            string all = text.ToString();
            return new PublicSuffixList(all, Sorted(all, rules), Sorted(all, wildcardParents), Sorted(all, exceptions));
        }

        /// <summary>
        /// Whether <paramref name="domain"/> (lower case, A-labels, no leading or trailing dot) is a
        /// public suffix: the prevailing rule's public suffix is the whole domain. A single-label
        /// domain is one (the implicit <c>*</c> rule).
        /// </summary>
        internal bool IsPublicSuffix(string domain)
        {
            if (string.IsNullOrEmpty(domain))
                return true;

            // An exception rule matching any tail prevails, and its public suffix (the tail minus
            // its leftmost label) is shorter than the domain.
            int start = 0;
            while (true)
            {
                if (Contains(_exceptions, domain, start))
                    return false;

                int dot = domain.IndexOf('.', start);
                if (dot < 0)
                    break;

                start = dot + 1;
            }

            if (Contains(_rules, domain, 0))
                return true;

            int firstDot = domain.IndexOf('.');
            if (firstDot < 0)
                return true;

            return Contains(_wildcardParents, domain, firstDot + 1);
        }

        private bool Contains(int[] index, string key, int keyStart)
        {
            int lo = 0;
            int hi = index.Length - 1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                int c = CompareRuleToKey(_text, index[mid], key, keyStart);
                if (c == 0)
                    return true;

                if (c < 0)
                    lo = mid + 1;
                else
                    hi = mid - 1;
            }

            return false;
        }

        // Ordinal comparison of the rule at text[ruleStart..'\n') with key[keyStart..]; the end of
        // either sorts before every character, matching RuleComparer.
        private static int CompareRuleToKey(string text, int ruleStart, string key, int keyStart)
        {
            int i = ruleStart;
            int j = keyStart;
            while (true)
            {
                char r = text[i];
                bool keyEnd = j == key.Length;
                if (r == '\n')
                    return keyEnd ? 0 : -1;

                if (keyEnd)
                    return 1;

                char k = key[j];
                if (r != k)
                    return r < k ? -1 : 1;

                i++;
                j++;
            }
        }

        private static int[] Sorted(string text, List<int> offsets)
        {
            int[] array = offsets.ToArray();
            Array.Sort(array, new RuleComparer(text));
            return array;
        }

        private static bool TryToALabels(string rule, ref IdnMapping idn, out string ascii)
        {
            ascii = null;
            for (int i = 0; i < rule.Length; i++)
            {
                char c = rule[i];
                if (c == '*' || c == '!' || c <= ' ')
                    return false;
            }

            bool isAscii = true;
            for (int i = 0; i < rule.Length; i++)
            {
                if (rule[i] > 0x7F)
                {
                    isAscii = false;
                    break;
                }
            }

            if (isAscii)
            {
                ascii = rule.ToLowerInvariant();
                return true;
            }

            try
            {
                idn ??= new IdnMapping();
                ascii = idn.GetAscii(rule).ToLowerInvariant();
                return true;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        // Orders rule offsets by the rule text up to '\n' (ordinal; a shorter prefix first).
        private sealed class RuleComparer : IComparer<int>
        {
            private readonly string _text;

            internal RuleComparer(string text)
            {
                _text = text;
            }

            public int Compare(int x, int y)
            {
                if (x == y)
                    return 0;

                int i = x;
                int j = y;
                while (true)
                {
                    char a = _text[i];
                    char b = _text[j];
                    if (a == b)
                    {
                        if (a == '\n')
                            return 0;

                        i++;
                        j++;
                        continue;
                    }

                    if (a == '\n')
                        return -1;

                    if (b == '\n')
                        return 1;

                    return a < b ? -1 : 1;
                }
            }
        }
    }
}
