#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Middleware
{
    /// <summary>The <c>SameSite</c> cookie attribute (RFC 6265bis section 5.5): when a cookie is sent on cross-site requests.</summary>
    public enum CookieSameSite
    {
        /// <summary>No <c>SameSite</c> attribute (or an unknown value); the jar sends the cookie on cross-site requests too.</summary>
        Unspecified,
        /// <summary>Sent on same-site requests, and on cross-site requests only when the method is GET, HEAD or OPTIONS.</summary>
        Lax,
        /// <summary>Sent on same-site requests only.</summary>
        Strict,
        /// <summary>Sent on cross-site requests too.</summary>
        None
    }

    /// <summary>
    /// One cookie of a <see cref="CookieJar.CreateSnapshot"/> result, in the form
    /// <see cref="CookieJar.RestoreSnapshot"/> takes back. Read the properties to serialize a cookie and
    /// use the constructor to rebuild it.
    /// </summary>
    /// <remarks>
    /// <see cref="Value"/> is a credential: whoever holds a session or "remember me" cookie is signed in
    /// as its user. <see cref="ToString"/> never shows it, but a serializer that reads the properties
    /// does. See <see cref="CookieJar.CreateSnapshot"/> for where a snapshot may be stored.
    /// </remarks>
    public readonly struct CookieSnapshotEntry
    {
        /// <summary>
        /// Creates an entry. Nothing is validated here: <see cref="CookieJar.RestoreSnapshot"/> skips an
        /// entry that no <c>Set-Cookie</c> header could have stored.
        /// </summary>
        /// <param name="name">Cookie name.</param>
        /// <param name="value">Cookie value (a credential).</param>
        /// <param name="domain">The request host for a host-only cookie, otherwise the <c>Domain</c> attribute value.</param>
        /// <param name="hostOnly">Whether the cookie goes to exactly <paramref name="domain"/> and not to its subdomains.</param>
        /// <param name="path">Cookie path; starts with <c>/</c>.</param>
        /// <param name="expiresAtUtc">Expiry time, or <c>null</c> for a session cookie. An unspecified <see cref="DateTime.Kind"/> means UTC; local time is converted.</param>
        /// <param name="secure">Whether the cookie is sent over https only.</param>
        /// <param name="httpOnly">Whether the cookie carried the <c>HttpOnly</c> attribute.</param>
        /// <param name="sameSite">The <c>SameSite</c> attribute.</param>
        /// <param name="createdAtUtc">Creation time, which orders cookies in the <c>Cookie</c> header (RFC 6265 section 5.4). Converted like <paramref name="expiresAtUtc"/>.</param>
        public CookieSnapshotEntry(
            string name,
            string value,
            string domain,
            bool hostOnly,
            string path,
            DateTime? expiresAtUtc,
            bool secure,
            bool httpOnly,
            CookieSameSite sameSite,
            DateTime createdAtUtc)
        {
            Name = name;
            Value = value;
            Domain = domain;
            HostOnly = hostOnly;
            Path = path;
            ExpiresAtUtc = expiresAtUtc.HasValue ? CookieJar.ToUtc(expiresAtUtc.Value) : (DateTime?)null;
            Secure = secure;
            HttpOnly = httpOnly;
            SameSite = sameSite;
            CreatedAtUtc = CookieJar.ToUtc(createdAtUtc);
        }

        /// <summary>Cookie name.</summary>
        public string Name { get; }

        /// <summary>Cookie value. A credential: never log it.</summary>
        public string Value { get; }

        /// <summary>The request host for a host-only cookie, otherwise the <c>Domain</c> attribute value; lower case, A-label form, no leading dot in a snapshot the jar created.</summary>
        public string Domain { get; }

        /// <summary>Whether the cookie goes to exactly <see cref="Domain"/> and not to its subdomains.</summary>
        public bool HostOnly { get; }

        /// <summary>Cookie path.</summary>
        public string Path { get; }

        /// <summary>Expiry time in UTC, or <c>null</c> for a session cookie.</summary>
        public DateTime? ExpiresAtUtc { get; }

        /// <summary>Whether the cookie is sent over https only.</summary>
        public bool Secure { get; }

        /// <summary>Whether the cookie carried the <c>HttpOnly</c> attribute.</summary>
        public bool HttpOnly { get; }

        /// <summary>The <c>SameSite</c> attribute.</summary>
        public CookieSameSite SameSite { get; }

        /// <summary>Creation time in UTC.</summary>
        public DateTime CreatedAtUtc { get; }

        /// <summary>The cookie's name, domain and path for diagnostics; the value is always replaced by <c>[REDACTED]</c>.</summary>
        public override string ToString()
        {
            return Name + "=" + RedactionDefaults.Placeholder + "; Domain=" + Domain + "; Path=" + Path;
        }
    }

    /// <summary>
    /// Thread-safe RFC 6265 style cookie jar with bounded in-memory storage.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Public suffixes (RFC 6265 section 5.3 step 5): a <c>Domain</c> attribute that names a public
    /// suffix, such as <c>co.uk</c>, <c>s3.amazonaws.com</c> or <c>nsw.edu.au</c>, is rejected, so no
    /// site can set a cookie for every site under that suffix; when the request host itself equals
    /// the suffix the cookie is stored host-only instead. By default the jar decides with the Public
    /// Suffix List (ICANN and private sections) that the <c>TurboHTTP.PublicSuffix</c> assembly
    /// bundles. That assembly registers the list at startup and the list is decoded the first time a
    /// jar needs it (the first stored cookie), so an application that never stores a cookie pays
    /// nothing. Defining <c>TURBOHTTP_NO_PUBLIC_SUFFIX_LIST</c> (Player Settings &gt; Scripting
    /// Define Symbols) leaves the assembly and its data out of the build; the jar then falls back to
    /// a small built-in list of common suffixes. The constructor's <c>isPublicSuffix</c> predicate
    /// replaces both.
    /// </para>
    /// <para>
    /// Hosts and <c>Domain</c> attributes are compared in their A-label (punycode) form (RFC 6265
    /// section 5.1.2), so a cookie set by <c>https://bücher.example</c> with
    /// <c>Domain=xn--bcher-kva.example</c> is stored and sent back.
    /// </para>
    /// </remarks>
    public sealed class CookieJar : IDisposable
    {
        // The Public Suffix List TurboHTTP.PublicSuffix registers at startup (#772); null when that
        // assembly is not built (TURBOHTTP_NO_PUBLIC_SUFFIX_LIST). Written once per domain load,
        // read by every jar: Volatile for the ARM64 / 32-bit IL2CPP memory model.
        private static Func<string, bool> s_registeredPublicSuffixList;

        private static readonly HashSet<string> CommonSecondLevelPublicSuffixes = new HashSet<string>(StringComparer.Ordinal)
        {
            "ac",
            "co",
            "com",
            "edu",
            "gov",
            "net",
            "org",
            "ne",
            "or",
            "go",
            "mil"
        };

        // Fallback denylist for common multi-label public suffixes, used only when no Public Suffix
        // List is registered (TURBOHTTP_NO_PUBLIC_SUFFIX_LIST) and the jar has no predicate (#772).
        // This is not a complete PSL implementation.
        private static readonly HashSet<string> KnownMultiLabelPublicSuffixes = new HashSet<string>(StringComparer.Ordinal)
        {
            "ac.jp",
            "ac.in",
            "ac.nz",
            "ac.uk",
            "co.in",
            "co.jp",
            "co.nz",
            "co.uk",
            "com.au",
            "com.br",
            "com.cn",
            "com.mx",
            "com.sg",
            "com.tr",
            "edu.au",
            "edu.cn",
            "edu.sg",
            "edu.tr",
            "firm.in",
            "gen.in",
            "gob.mx",
            "go.jp",
            "gov.cn",
            "gov.sg",
            "gov.tr",
            "gov.au",
            "gov.uk",
            "ind.in",
            "ne.jp",
            "net.br",
            "net.cn",
            "net.in",
            "net.au",
            "net.nz",
            "net.sg",
            "net.tr",
            "nic.in",
            "org.br",
            "org.cn",
            "org.in",
            "org.mx",
            "org.au",
            "org.nz",
            "org.uk",
            "org.sg",
            "org.tr",
            "res.in",
            "sch.uk",
            // Shared-hosting suffixes from the private section of the Public Suffix List: every
            // tenant gets a subdomain, so a Domain cookie on the suffix would reach all tenants.
            "amazonaws.com",
            "appspot.com",
            "azurewebsites.net",
            "azurestaticapps.net",
            "blogspot.com",
            "cloudapp.net",
            "cloudfront.net",
            "elasticbeanstalk.com",
            "firebaseapp.com",
            "fly.dev",
            "github.io",
            "githubusercontent.com",
            "gitlab.io",
            "glitch.me",
            "herokuapp.com",
            "netlify.app",
            "ngrok.io",
            "onrender.com",
            "pages.dev",
            "vercel.app",
            "web.app",
            "workers.dev"
        };

        /// <summary>RFC 6265bis 5.6: a cookie whose name plus value exceeds this is ignored.</summary>
        internal const int MaxNameValueLength = 4096;

        /// <summary>RFC 6265bis 5.6: an attribute value longer than this is ignored.</summary>
        internal const int MaxAttributeValueLength = 1024;

        private static readonly Comparison<CookieRecord> LeastRecentlyUsedFirst = CompareLeastRecentlyUsedFirst;
        private static readonly Comparison<CookieRecord> StorageOrder = (a, b) => a.Slot.CompareTo(b.Slot);

        // Guards every field below up to _recordVisits, and CookieRecord.LastAccessedTicks and
        // DomainIndex. A plain monitor, never disposed, so Dispose cannot race a thread inside or
        // waiting for the lock (#757). No caller code (the public-suffix predicate, the header or
        // snapshot list) runs under it (#769).
        private readonly object _lock = new object();
        private readonly Dictionary<string, CookieRecord> _cookies = new Dictionary<string, CookieRecord>(StringComparer.Ordinal);

        // Kept in step with _cookies by StoreUnsafe, RemoveUnsafe and Clear: the cookies of each exact
        // Domain (#762) and the number of cookies of each LimitGroup (#769), neither with empty entries.
        private readonly Dictionary<DomainTail, List<CookieRecord>> _cookiesByDomain =
            new Dictionary<DomainTail, List<CookieRecord>>(DomainTailComparer.Instance);
        private readonly Dictionary<string, int> _limitGroupCounts = new Dictionary<string, int>(StringComparer.Ordinal);

        // Slots of removed cookies, reused last-freed-first (CookieRecord.Slot).
        private readonly Stack<int> _freeSlots = new Stack<int>();

        // No stored cookie expires before this time, so an earlier clock needs no sweep. May be too
        // early after a removal: that costs one sweep, which corrects it.
        private long _earliestExpiryTicks = long.MaxValue;
        private long _recordVisits;

        private readonly int _maxCookiesPerDomain;
        private readonly int _maxTotalCookies;
        private readonly Func<string, bool> _isPublicSuffix;
        private readonly bool _useRegisteredPublicSuffixList;
        private readonly Func<DateTime> _utcNow;
        private int _disposed;

        private sealed class CookieRecord
        {
            public string Name;
            public string Value;
            public string Domain;
            public bool HostOnly;
            public string Path;
            public DateTime? ExpiresAtUtc;
            public bool Secure;
            public bool HttpOnly;
            public CookieSameSite SameSite;
            public DateTime CreatedAtUtc;

            // Identity of the cookie (BuildCookieKey), the key in _cookies.
            public string Key;

            // Registrable domain the per-domain limit counts against (GetLimitGroup); set before
            // the record is stored. Null in a parsed Set-Cookie line that deletes its cookie.
            public string LimitGroup;

            // Rank in storage order: the entry a Dictionary without the index would enumerate the
            // cookie at (a replacement keeps it, a new cookie takes the last freed one). It orders the
            // header's cookies that tie on every RFC 6265 section 5.4 rule. Set when stored, then fixed.
            public int Slot;

            // Position in the _cookiesByDomain list; only under the jar's lock.
            public int DomainIndex;

            // Read and written only under the jar's lock (no torn 64-bit access on 32-bit IL2CPP).
            public long LastAccessedTicks;
        }

        // A domain, or the tail of a host from Start on, as an index key: a lookup probes the parent
        // domains of the host without allocating their strings. Stored keys have Start 0.
        private readonly struct DomainTail
        {
            public readonly string Text;
            public readonly int Start;
            public readonly int Hash;

            public DomainTail(string text, int start, int hash)
            {
                Text = text;
                Start = start;
                Hash = hash;
            }

            public DomainTail(string domain)
                : this(domain, 0, 0)
            {
                for (int i = domain.Length - 1; i >= 0; i--)
                    Hash = ExtendHash(Hash, domain[i]);
            }

            // Hashes from the last character to the first, so one pass over a host gives the hash of
            // each of its tails.
            public static int ExtendHash(int hash, char previous)
            {
                return unchecked((hash * 31) + previous);
            }
        }

        private sealed class DomainTailComparer : IEqualityComparer<DomainTail>
        {
            public static readonly DomainTailComparer Instance = new DomainTailComparer();

            public bool Equals(DomainTail x, DomainTail y)
            {
                int length = x.Text.Length - x.Start;
                return length == y.Text.Length - y.Start
                       && string.CompareOrdinal(x.Text, x.Start, y.Text, y.Start, length) == 0;
            }

            public int GetHashCode(DomainTail tail) => tail.Hash;
        }

        /// <summary>Creates an empty, bounded cookie jar.</summary>
        /// <param name="maxCookiesPerDomain">
        /// Per-domain cookie limit, counted by registrable domain (public suffix plus one label, by
        /// the same public-suffix check as <paramref name="isPublicSuffix"/>): cookies for
        /// <c>a.example.com</c>, <c>b.example.com</c> and <c>example.com</c> share one budget, and
        /// IP-literal hosts count by the exact address. Enforced before the total limit (RFC 6265
        /// section 5.3), evicting the domain's least recently used cookies, so one site cannot
        /// evict other sites' cookies.
        /// </param>
        /// <param name="maxTotalCookies">Total cookie limit, enforced after the per-domain limit; least recently used cookies are evicted first.</param>
        /// <param name="isPublicSuffix">
        /// Optional predicate that reports whether a lower-case domain in A-label form (no leading
        /// dot, at least two labels) is a public suffix, for example backed by a fresher Public
        /// Suffix List or by the application's own rules. When set it replaces the bundled Public
        /// Suffix List and the built-in fallback list; a domain with a single label is a public
        /// suffix either way. A <c>Domain</c> attribute naming a public suffix is rejected unless it
        /// equals the request host, in which case the cookie becomes host-only (RFC 6265 section 5.3
        /// step 5). It also drives the per-domain limit grouping (see
        /// <paramref name="maxCookiesPerDomain"/>): it is called for each tail of every cookie domain
        /// of a response, host-only cookies included, once per distinct domain per response, also for
        /// a cookie the jar then ignores. Called on the thread that stores the cookies, outside the
        /// jar's lock, so calls can overlap; it must be fast, thread-safe and must not call back into
        /// the jar.
        /// </param>
        public CookieJar(int maxCookiesPerDomain = 50, int maxTotalCookies = 3000, Func<string, bool> isPublicSuffix = null)
            : this(maxCookiesPerDomain, maxTotalCookies, isPublicSuffix, useRegisteredPublicSuffixList: true, utcNow: null)
        {
        }

        /// <summary>
        /// Test seam: <paramref name="useRegisteredPublicSuffixList"/> <c>false</c> makes a jar
        /// without a predicate use the built-in fallback list even when the Public Suffix List is
        /// registered (#772); <paramref name="utcNow"/> is the jar's clock (null:
        /// <see cref="DateTime.UtcNow"/>, #768).
        /// </summary>
        internal CookieJar(
            int maxCookiesPerDomain,
            int maxTotalCookies,
            Func<string, bool> isPublicSuffix,
            bool useRegisteredPublicSuffixList,
            Func<DateTime> utcNow)
        {
            if (maxCookiesPerDomain <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxCookiesPerDomain), maxCookiesPerDomain, "Must be > 0.");
            if (maxTotalCookies <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxTotalCookies), maxTotalCookies, "Must be > 0.");

            _maxCookiesPerDomain = maxCookiesPerDomain;
            _maxTotalCookies = maxTotalCookies;
            _isPublicSuffix = isPublicSuffix;
            _useRegisteredPublicSuffixList = useRegisteredPublicSuffixList;
            _utcNow = utcNow;
        }

        /// <summary>
        /// Registers the Public Suffix List that jars without an <c>isPublicSuffix</c> predicate use
        /// (#772). Called by <c>TurboHTTP.PublicSuffix</c> at startup, so this module never
        /// references that assembly. Idempotent; the last registration wins.
        /// </summary>
        /// <param name="isPublicSuffix">
        /// Reports whether a lower-case A-label domain with at least two labels is a public suffix;
        /// called by any thread that stores cookies, so it must be thread-safe; must not call back into a jar.
        /// </param>
        internal static void RegisterPublicSuffixList(Func<string, bool> isPublicSuffix)
        {
            if (isPublicSuffix == null)
                throw new ArgumentNullException(nameof(isPublicSuffix));

            Volatile.Write(ref s_registeredPublicSuffixList, isPublicSuffix);
        }

        /// <summary>Whether a Public Suffix List is registered (diagnostics and tests).</summary>
        internal static bool IsPublicSuffixListRegistered => Volatile.Read(ref s_registeredPublicSuffixList) != null;

        // The predicate the public-suffix checks use: the caller's, else the registered list, else
        // null (the built-in fallback list, IsPublicSuffix). Resolved per call, so a jar created
        // before the registration ran still picks the list up.
        private Func<string, bool> ResolvePublicSuffixMatcher()
        {
            if (_isPublicSuffix != null)
                return _isPublicSuffix;

            return _useRegisteredPublicSuffixList ? Volatile.Read(ref s_registeredPublicSuffixList) : null;
        }

        /// <summary>Number of stored cookies. May include expired cookies that have not been swept yet. Thread-safe.</summary>
        /// <exception cref="ObjectDisposedException">The jar is disposed.</exception>
        public int Count
        {
            get
            {
                ThrowIfDisposed();
                lock (_lock)
                {
                    return _cookies.Count;
                }
            }
        }

        /// <summary>
        /// Test seam (#762, #769): how many times the jar has looked at a stored cookie while it looked
        /// for matching, expired, shadowed or least recently used ones.
        /// </summary>
        internal long RecordVisits
        {
            get
            {
                lock (_lock)
                {
                    return _recordVisits;
                }
            }
        }

        /// <summary>Number of stored cookies whose domain equals <paramref name="domain"/> (compared case-insensitively in A-label form, leading dot ignored); 0 for a null or blank domain. Thread-safe.</summary>
        public int GetDomainCount(string domain)
        {
            ThrowIfDisposed();
            if (string.IsNullOrWhiteSpace(domain))
                return 0;

            var normalizedDomain = NormalizeLookupDomain(domain);
            lock (_lock)
            {
                return _cookiesByDomain.TryGetValue(new DomainTail(normalizedDomain), out var cookies) ? cookies.Count : 0;
            }
        }

        /// <summary>
        /// Removes the stored cookie identified by <paramref name="name"/>, <paramref name="domain"/>
        /// and <paramref name="path"/>, the same triple that identifies a cookie when a Set-Cookie
        /// header replaces it (RFC 6265 section 5.3 step 11).
        /// </summary>
        /// <param name="name">Cookie name, compared case-sensitively.</param>
        /// <param name="domain">
        /// Cookie domain: the request host for a host-only cookie, otherwise the <c>Domain</c>
        /// attribute value. Compared case-insensitively in A-label form; a leading dot is ignored.
        /// </param>
        /// <param name="path">Cookie path; <c>null</c>, empty or a value not starting with <c>/</c> means <c>/</c>.</param>
        /// <returns><c>true</c> if a cookie was removed; otherwise <c>false</c>.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="name"/> or <paramref name="domain"/> is <c>null</c>.</exception>
        /// <exception cref="ObjectDisposedException">The jar has been disposed.</exception>
        public bool Remove(string name, string domain, string path = "/")
        {
            ThrowIfDisposed();
            if (name == null)
                throw new ArgumentNullException(nameof(name));
            if (domain == null)
                throw new ArgumentNullException(nameof(domain));

            var key = BuildCookieKey(name, NormalizeLookupDomain(domain), NormalizePath(path));
            lock (_lock)
            {
                return RemoveUnsafe(key);
            }
        }

        /// <summary>Removes every cookie from the jar.</summary>
        /// <exception cref="ObjectDisposedException">The jar has been disposed.</exception>
        public void Clear()
        {
            ThrowIfDisposed();
            lock (_lock)
            {
                _cookies.Clear();
                _cookiesByDomain.Clear();
                _limitGroupCounts.Clear();
                _freeSlots.Clear();
                _earliestExpiryTicks = long.MaxValue;
            }
        }

        /// <summary>
        /// Copies the unexpired cookies out of the jar, so the application can store them and give them
        /// to <see cref="RestoreSnapshot"/> after a restart. The jar is not changed. Thread-safe.
        /// </summary>
        /// <remarks>
        /// <para>
        /// A snapshot holds credentials: anyone who reads it can act as the signed-in user, and it
        /// includes <c>Secure</c> and <c>HttpOnly</c> cookies. Store it only encrypted with a key the
        /// platform protects (iOS Keychain, Android Keystore, Windows DPAPI). Do not write it to
        /// <c>PlayerPrefs</c>, to a plain file (<c>Application.persistentDataPath</c> included, which
        /// device backups can copy), to logs, analytics or crash reports, or to source control. Delete
        /// the stored snapshot on logout, together with <see cref="Clear"/>.
        /// </para>
        /// <para>
        /// Take the snapshot before the client is disposed: a <see cref="CookieInterceptor"/> that
        /// created its own jar disposes it.
        /// </para>
        /// </remarks>
        /// <param name="includeSessionCookies">
        /// Whether to include cookies without an expiry time. A server expects them to end with the
        /// session (RFC 6265 section 5.3), so they are left out by default; include them to move a live
        /// session to another jar.
        /// </param>
        /// <returns>The cookies, in no particular order; empty when there are none.</returns>
        /// <exception cref="ObjectDisposedException">The jar has been disposed.</exception>
        public IReadOnlyList<CookieSnapshotEntry> CreateSnapshot(bool includeSessionCookies = false)
        {
            ThrowIfDisposed();

            var nowUtc = ResolveUtcNow(null);
            var snapshot = new List<CookieSnapshotEntry>();
            lock (_lock)
            {
                foreach (var cookie in _cookies.Values)
                {
                    if (cookie.ExpiresAtUtc.HasValue ? cookie.ExpiresAtUtc.Value <= nowUtc : !includeSessionCookies)
                        continue;

                    snapshot.Add(new CookieSnapshotEntry(
                        cookie.Name,
                        cookie.Value,
                        cookie.Domain,
                        cookie.HostOnly,
                        cookie.Path,
                        cookie.ExpiresAtUtc,
                        cookie.Secure,
                        cookie.HttpOnly,
                        cookie.SameSite,
                        cookie.CreatedAtUtc));
                }
            }

            return snapshot;
        }

        /// <summary>
        /// Adds the cookies of a snapshot to the jar under the rules of a <c>Set-Cookie</c> header
        /// (RFC 6265 section 5.3): an entry replaces the stored cookie with the same name, domain and
        /// path, other stored cookies stay, and the per-domain and total limits apply. Call
        /// <see cref="Clear"/> first to replace the whole content. Thread-safe.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The snapshot is not trusted. An entry is silently skipped when it has expired or when no
        /// server could have set it: a malformed or oversized name or value, a path that does not start
        /// with <c>/</c>, a domain that is not a host name, a <c>Domain</c> cookie on a public suffix
        /// (by the list in force now) or on an IP address, or a <c>__Secure-</c> or <c>__Host-</c> name
        /// without the attributes the prefix requires. The checks cannot tell whether the server did
        /// set the cookie, so the store that holds the snapshot must protect its integrity as well as
        /// its secrecy.
        /// </para>
        /// <para>
        /// A snapshot does not record whether a cookie without <c>Secure</c> came over https, so such an
        /// entry is treated like one from an insecure origin: it is skipped when it would shadow a
        /// <c>Secure</c> cookie that was in the jar before the call. A creation time in the future
        /// becomes the current time.
        /// </para>
        /// </remarks>
        /// <param name="snapshot">Entries from <see cref="CreateSnapshot"/>, possibly rebuilt from storage. It must not change during the call.</param>
        /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> is <c>null</c>.</exception>
        /// <exception cref="ObjectDisposedException">The jar has been disposed.</exception>
        public void RestoreSnapshot(IReadOnlyList<CookieSnapshotEntry> snapshot)
        {
            ThrowIfDisposed();
            if (snapshot == null)
                throw new ArgumentNullException(nameof(snapshot));
            if (snapshot.Count == 0)
                return;

            var nowUtc = ResolveUtcNow(null);
            var isPublicSuffix = ResolvePublicSuffixMatcher();
            var parsed = new List<CookieRecord>();
            Dictionary<string, string> limitGroups = null;
            for (int i = 0; i < snapshot.Count; i++)
            {
                if (!TryParseSnapshotEntry(snapshot[i], nowUtc, isPublicSuffix, out var cookie, out var isIpHost))
                    continue;

                cookie.LimitGroup = ResolveLimitGroup(ref limitGroups, cookie.Domain, isIpHost, isPublicSuffix);
                parsed.Add(cookie);
            }

            var accepted = new List<CookieRecord>(parsed.Count);
            lock (_lock)
            {
                RemoveExpiredUnsafe(nowUtc);

                // Accept first, store afterwards: the shadowing check compares with the cookies the jar
                // held before the call, not with other entries. A Secure cookie and a non-secure one on
                // a deeper path are a pair an https origin can set, so they must round-trip together.
                for (int i = 0; i < parsed.Count; i++)
                {
                    if (parsed[i].Secure || !ShadowsSecureCookieUnsafe(parsed[i]))
                        accepted.Add(parsed[i]);
                }

                for (int i = 0; i < accepted.Count; i++)
                    StoreUnsafe(accepted[i]);

                EnforceLimitsUnsafe(limitGroups);
            }
        }

        /// <summary>
        /// The record a server would have created for <paramref name="entry"/>; false when the entry has
        /// expired or no server could have set it. The entry is written as the Set-Cookie line of an
        /// https response from its own domain and read back by <see cref="TryParseSetCookie"/>, so a
        /// snapshot passes exactly the checks a header passes. A field the parser cut, trimmed, ignored
        /// or defaulted (a <c>;</c> in a value, a <c>Domain</c> on a public suffix) comes back different,
        /// and the entry is rejected.
        /// </summary>
        private static bool TryParseSnapshotEntry(
            CookieSnapshotEntry entry,
            DateTime nowUtc,
            Func<string, bool> isPublicSuffix,
            out CookieRecord cookie,
            out bool isIpHost)
        {
            cookie = null;
            isIpHost = false;

            if (entry.ExpiresAtUtc.HasValue && entry.ExpiresAtUtc.Value <= nowUtc)
                return false;

            var path = entry.Path;
            if (string.IsNullOrEmpty(path) || path[0] != '/')
                return false;

            // A Path attribute cannot carry a ';' or more than MaxAttributeValueLength characters, but
            // the default-path of a request URI (RFC 6265 section 5.1.4) can: such a path comes from
            // the URI instead. A URI path is percent-encoded ASCII; anything else would also make Unity
            // Mono throw while it escapes a lone surrogate.
            bool usePathAttribute = path.Length <= MaxAttributeValueLength && path.IndexOf(';') < 0;
            if (!usePathAttribute && ContainsNonLatin1Character(path))
                return false;

            var domain = NormalizeLookupDomain(entry.Domain);
            if (!Uri.TryCreate(
                    "https://" + domain + (usePathAttribute ? "/" : path + "/"),
                    UriKind.Absolute,
                    out var origin))
            {
                return false;
            }

            var line = new StringBuilder();
            line.Append(entry.Name).Append('=').Append(entry.Value);
            if (usePathAttribute)
                line.Append("; Path=").Append(path);
            if (!entry.HostOnly)
                line.Append("; Domain=").Append(domain);
            if (entry.Secure)
                line.Append("; Secure");
            if (entry.HttpOnly)
                line.Append("; HttpOnly");
            if (entry.SameSite != CookieSameSite.Unspecified)
                line.Append("; SameSite=").Append(SameSiteAttributeValue(entry.SameSite));

            if (!TryParseSetCookie(origin, line.ToString(), nowUtc, isPublicSuffix, out var parsed, out _))
                return false;

            if (!string.Equals(parsed.Name, entry.Name, StringComparison.Ordinal)
                || !string.Equals(parsed.Value, entry.Value, StringComparison.Ordinal)
                || !string.Equals(parsed.Domain, domain, StringComparison.Ordinal)
                || !string.Equals(parsed.Path, path, StringComparison.Ordinal)
                || parsed.HostOnly != entry.HostOnly
                || parsed.Secure != entry.Secure
                || parsed.HttpOnly != entry.HttpOnly
                || parsed.SameSite != entry.SameSite)
            {
                return false;
            }

            parsed.ExpiresAtUtc = entry.ExpiresAtUtc;
            if (entry.CreatedAtUtc < nowUtc)
                parsed.CreatedAtUtc = entry.CreatedAtUtc;

            cookie = parsed;
            isIpHost = IsIpHost(origin);
            return true;
        }

        /// <summary>Stores the cookies of <c>Set-Cookie</c> header values received from <paramref name="requestUri"/> (RFC 6265 section 5.3). A header that is malformed, over the size limits, names a public suffix or a domain that does not match the request host, or would shadow a Secure cookie from an insecure origin is silently ignored; an already expired cookie deletes the stored one. Oldest cookies are evicted at the per-domain and total limits. Thread-safe.</summary>
        /// <param name="requestUri">The URI of the request the response answered; supplies the default domain, path and secure flag.</param>
        /// <param name="setCookieHeaders">Raw header values, one per <c>Set-Cookie</c> line; null or empty is a no-op.</param>
        /// <exception cref="ArgumentNullException"><paramref name="requestUri"/> is null.</exception>
        /// <exception cref="ObjectDisposedException">The jar is disposed.</exception>
        public void StoreFromSetCookieHeaders(Uri requestUri, IReadOnlyList<string> setCookieHeaders)
        {
            StoreCore(requestUri, setCookieHeaders, utcNowOverride: null);
        }

        /// <summary>Obsolete: like <see cref="StoreFromSetCookieHeaders(Uri, IReadOnlyList{string})"/>, with a caller-supplied time that was meant for tests only.</summary>
        /// <param name="requestUri">The URI of the request the response answered; supplies the default domain, path and secure flag.</param>
        /// <param name="setCookieHeaders">Raw header values, one per <c>Set-Cookie</c> line; null or empty is a no-op.</param>
        /// <param name="utcNowOverride">The time to store the cookies at; null uses the current UTC time.</param>
        /// <exception cref="ArgumentNullException"><paramref name="requestUri"/> is null.</exception>
        /// <exception cref="ObjectDisposedException">The jar is disposed.</exception>
        [Obsolete("Call StoreFromSetCookieHeaders(requestUri, setCookieHeaders): utcNowOverride was meant for tests only. Will be removed in v1.2.")]
        public void StoreFromSetCookieHeaders(
            Uri requestUri,
            IReadOnlyList<string> setCookieHeaders,
            DateTime? utcNowOverride)
        {
            StoreCore(requestUri, setCookieHeaders, utcNowOverride);
        }

        private void StoreCore(Uri requestUri, IReadOnlyList<string> setCookieHeaders, DateTime? utcNowOverride)
        {
            ThrowIfDisposed();

            if (requestUri == null)
                throw new ArgumentNullException(nameof(requestUri));
            if (setCookieHeaders == null || setCookieHeaders.Count == 0)
                return;

            var nowUtc = ResolveUtcNow(utcNowOverride);
            var isPublicSuffix = ResolvePublicSuffixMatcher();
            bool isSecureOrigin = string.Equals(requestUri.Scheme, "https", StringComparison.OrdinalIgnoreCase);
            bool isIpHost = requestUri.HostNameType == UriHostNameType.IPv4 ||
                            requestUri.HostNameType == UriHostNameType.IPv6;

            // Parsing and the public-suffix checks need no jar state, so they run before the lock is
            // taken: a long response or a slow predicate does not hold up other requests (#769).
            // Every stored domain domain-matches the request host, so one response names at most
            // one domain per label of the host: resolve each limit group once per response.
            var parsed = new List<CookieRecord>(setCookieHeaders.Count);
            Dictionary<string, string> limitGroups = null;
            for (int i = 0; i < setCookieHeaders.Count; i++)
            {
                var line = setCookieHeaders[i];
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                if (!TryParseSetCookie(requestUri, line, nowUtc, isPublicSuffix, out var cookie, out var shouldDelete))
                    continue;

                if (!shouldDelete)
                    cookie.LimitGroup = ResolveLimitGroup(ref limitGroups, cookie.Domain, isIpHost, isPublicSuffix);

                parsed.Add(cookie);
            }

            lock (_lock)
            {
                RemoveExpiredUnsafe(nowUtc);

                for (int i = 0; i < parsed.Count; i++)
                {
                    var cookie = parsed[i];

                    // RFC 6265bis 5.7 ("leave secure cookies alone"): a non-secure origin can neither
                    // create, overwrite nor delete a cookie that shadows an existing Secure cookie.
                    if (!cookie.Secure && !isSecureOrigin && ShadowsSecureCookieUnsafe(cookie))
                        continue;

                    if (cookie.LimitGroup == null)
                        RemoveUnsafe(cookie.Key);
                    else
                        StoreUnsafe(cookie);
                }

                EnforceLimitsUnsafe(limitGroups);
            }
        }

        /// <summary>Builds the <c>Cookie</c> header value for a request to <paramref name="requestUri"/> (RFC 6265 section 5.4): unexpired cookies whose domain, path, scheme and <c>SameSite</c> setting match, longest path first. Thread-safe.</summary>
        /// <param name="requestUri">The request URI.</param>
        /// <param name="method">The request method, for <c>SameSite</c> decisions.</param>
        /// <param name="isCrossSiteRequest">Whether the request is cross-site (<see cref="RequestMetadataKeys.IsCrossSiteRequest"/>).</param>
        /// <returns>The header value, or <c>null</c> when no cookie applies.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="requestUri"/> is null.</exception>
        /// <exception cref="ObjectDisposedException">The jar is disposed.</exception>
        public string GetCookieHeader(Uri requestUri, HttpMethod method, bool isCrossSiteRequest)
        {
            return GetCookieHeaderCore(requestUri, method, isCrossSiteRequest, utcNowOverride: null);
        }

        /// <summary>Obsolete: like <see cref="GetCookieHeader(Uri, HttpMethod, bool)"/>, with a caller-supplied time that was meant for tests only.</summary>
        /// <param name="requestUri">The request URI.</param>
        /// <param name="method">The request method, for <c>SameSite</c> decisions.</param>
        /// <param name="isCrossSiteRequest">Whether the request is cross-site (<see cref="RequestMetadataKeys.IsCrossSiteRequest"/>).</param>
        /// <param name="utcNowOverride">The time to look the cookies up at; null uses the current UTC time.</param>
        /// <returns>The header value, or <c>null</c> when no cookie applies.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="requestUri"/> is null.</exception>
        /// <exception cref="ObjectDisposedException">The jar is disposed.</exception>
        [Obsolete("Call GetCookieHeader(requestUri, method, isCrossSiteRequest): utcNowOverride was meant for tests only. Will be removed in v1.2.")]
        public string GetCookieHeader(
            Uri requestUri,
            HttpMethod method,
            bool isCrossSiteRequest,
            DateTime? utcNowOverride)
        {
            return GetCookieHeaderCore(requestUri, method, isCrossSiteRequest, utcNowOverride);
        }

        private string GetCookieHeaderCore(
            Uri requestUri,
            HttpMethod method,
            bool isCrossSiteRequest,
            DateTime? utcNowOverride)
        {
            ThrowIfDisposed();

            if (requestUri == null)
                throw new ArgumentNullException(nameof(requestUri));

            // An empty jar answers without allocating (#762). A relative URI still fails below.
            if (requestUri.IsAbsoluteUri)
            {
                lock (_lock)
                {
                    if (_cookies.Count == 0)
                        return null;
                }
            }

            var nowUtc = ResolveUtcNow(utcNowOverride);
            var nowTicks = nowUtc.Ticks;
            // RFC 6265 5.1.2: match on the canonical (A-label) host; a host with no A-label form
            // cannot be requested at all, so it gets no cookies.
            if (!TryGetCanonicalHost(requestUri, out var host))
                return null;

            var path = string.IsNullOrEmpty(requestUri.AbsolutePath) ? "/" : requestUri.AbsolutePath;
            bool isHttps = string.Equals(requestUri.Scheme, "https", StringComparison.OrdinalIgnoreCase);
            List<CookieRecord> matches = null;
            bool severalDomains = false;

            // The lock covers the expired-cookie sweep, the lookup and the last-access stamps. The
            // fields of a stored record that are read below never change (a replacement is a new
            // record), so the matches are sorted and serialized outside the lock.
            lock (_lock)
            {
                RemoveExpiredUnsafe(nowUtc);

                // RFC 6265 5.1.3: only the host itself and its parent domains, that is its tails after
                // a dot, can match. Walk them from the shortest; a host-only cookie needs the whole host.
                int hash = 0;
                for (int start = host.Length; start >= 0; start--)
                {
                    if ((start == 0 || host[start - 1] == '.')
                        && _cookiesByDomain.TryGetValue(new DomainTail(host, start, hash), out var cookies))
                    {
                        int matchesBefore = matches?.Count ?? 0;
                        _recordVisits += cookies.Count;
                        foreach (var cookie in cookies)
                        {
                            if (cookie.Secure && !isHttps)
                                continue;

                            if (cookie.HostOnly && start != 0)
                                continue;

                            if (!PathMatches(path, cookie.Path))
                                continue;

                            if (!SameSiteAllows(cookie.SameSite, method, isCrossSiteRequest))
                                continue;

                            cookie.LastAccessedTicks = nowTicks;
                            (matches ??= new List<CookieRecord>()).Add(cookie);
                        }

                        severalDomains |= matchesBefore > 0 && matches.Count > matchesBefore;
                    }

                    if (start > 0)
                        hash = DomainTail.ExtendHash(hash, host[start - 1]);
                }
            }

            if (matches == null)
                return null;

            // Cookies of different domains can tie on every rule below (same path length, creation-time
            // and name). List.Sort is not stable, so the order of such cookies depends on its input:
            // start from the storage order.
            if (severalDomains)
                matches.Sort(StorageOrder);

            // RFC 6265 section 5.4 step 2: longer paths first, then earlier creation-time first.
            matches.Sort((a, b) =>
            {
                int byPath = b.Path.Length.CompareTo(a.Path.Length);
                if (byPath != 0)
                    return byPath;

                int byCreated = a.CreatedAtUtc.CompareTo(b.CreatedAtUtc);
                if (byCreated != 0)
                    return byCreated;

                return string.CompareOrdinal(a.Name, b.Name);
            });

            return BuildCookieHeader(matches);
        }

        /// <summary>
        /// Marks the jar disposed. Idempotent and safe to call while other threads use the jar: it
        /// takes no lock and never throws. Calls that start afterwards throw
        /// <see cref="ObjectDisposedException"/>; a call already past that check completes normally.
        /// The cookie middleware drops the <c>Set-Cookie</c> of a response that arrives after disposal
        /// instead of failing the response.
        /// </summary>
        public void Dispose()
        {
            Interlocked.Exchange(ref _disposed, 1);
        }

        private static bool TryParseSetCookie(
            Uri requestUri,
            string line,
            DateTime nowUtc,
            Func<string, bool> isPublicSuffix,
            out CookieRecord cookie,
            out bool shouldDelete)
        {
            cookie = null;
            shouldDelete = false;

            // RFC 6265bis 5.6 step 1: a set-cookie-string containing a CTL character other than
            // HTAB is ignored entirely, so no stored name, value or attribute can carry one.
            if (ContainsForbiddenControlCharacter(line))
                return false;

            var segments = line.Split(';');
            if (segments.Length == 0)
                return false;

            var nameValue = segments[0].Trim();
            int eqIndex = nameValue.IndexOf('=');
            if (eqIndex <= 0)
                return false;

            var name = nameValue.Substring(0, eqIndex).Trim();
            // RFC 6265 4.1.1: the DQUOTEs of a quoted cookie-value are part of the value, and the
            // storage model (5.2) has no unquoting step, so the value is kept byte-for-byte.
            var value = nameValue.Substring(eqIndex + 1).Trim();
            if (name.Length == 0)
                return false;

            if (name.Length + value.Length > MaxNameValueLength)
                return false;

            // The jar only stores what the Cookie request header can carry: the field serializer
            // rejects characters above U+00FF (HttpFieldValidator).
            if (ContainsNonLatin1Character(name) || ContainsNonLatin1Character(value))
                return false;

            // RFC 6265 5.1.2: store under the canonical (A-label) host (#765).
            if (!TryGetCanonicalHost(requestUri, out var host))
                return false;

            bool isIpHost = requestUri.HostNameType == UriHostNameType.IPv4 ||
                            requestUri.HostNameType == UriHostNameType.IPv6;
            string domain = host;
            bool hostOnly = true;
            bool hasDomainAttribute = false;
            bool hasPathAttribute = false;
            string path = DefaultPath(requestUri.AbsolutePath);
            DateTime? expiresUtc = null;
            long? maxAgeSeconds = null;
            string domainAttributeValue = null;
            bool secure = false;
            bool httpOnly = false;
            CookieSameSite sameSite = CookieSameSite.Unspecified;

            for (int i = 1; i < segments.Length; i++)
            {
                var segment = segments[i].Trim();
                if (segment.Length == 0)
                    continue;

                int attrEq = segment.IndexOf('=');
                string attrName = attrEq > 0
                    ? segment.Substring(0, attrEq).Trim()
                    : segment;
                string attrValue = attrEq > 0
                    ? segment.Substring(attrEq + 1).Trim()
                    : string.Empty;

                // RFC 6265bis 5.6: an oversized attribute value is ignored, not the cookie.
                if (attrValue.Length > MaxAttributeValueLength)
                    continue;

                if (string.Equals(attrName, "Domain", StringComparison.OrdinalIgnoreCase))
                {
                    // RFC 6265 5.2.3: an empty value is ignored (not the cookie); the last
                    // non-empty Domain is evaluated after the loop (5.3 step 4).
                    if (attrValue.Length != 0)
                        domainAttributeValue = attrValue;

                    continue;
                }

                if (string.Equals(attrName, "Path", StringComparison.OrdinalIgnoreCase))
                {
                    hasPathAttribute = true;
                    path = !string.IsNullOrEmpty(attrValue) && attrValue[0] == '/'
                        ? attrValue
                        : DefaultPath(requestUri.AbsolutePath);
                    continue;
                }

                if (string.Equals(attrName, "Expires", StringComparison.OrdinalIgnoreCase))
                {
                    // RFC 6265 5.2.1: a value that is not a cookie-date leaves the attribute ignored.
                    if (TryParseCookieDate(attrValue, out var parsedExpires))
                        expiresUtc = parsedExpires;

                    continue;
                }

                if (string.Equals(attrName, "Max-Age", StringComparison.OrdinalIgnoreCase))
                {
                    // RFC 6265 5.2.2: a value that is not -?DIGIT+ leaves the attribute ignored, so
                    // an earlier valid Max-Age stays in force.
                    if (TryParseMaxAge(attrValue, out var seconds))
                        maxAgeSeconds = seconds;

                    continue;
                }

                if (string.Equals(attrName, "Secure", StringComparison.OrdinalIgnoreCase))
                {
                    secure = true;
                    continue;
                }

                if (string.Equals(attrName, "HttpOnly", StringComparison.OrdinalIgnoreCase))
                {
                    httpOnly = true;
                    continue;
                }

                if (string.Equals(attrName, "SameSite", StringComparison.OrdinalIgnoreCase))
                {
                    sameSite = ParseSameSite(attrValue);
                }
            }

            // RFC 6265 section 5.3 step 4: only the last (non-empty) Domain attribute is evaluated.
            if (domainAttributeValue != null)
            {
                // RFC 6265 5.2.3: drop a single leading dot, then lower-case.
                var normalizedDomain = (domainAttributeValue[0] == '.' ? domainAttributeValue.Substring(1) : domainAttributeValue)
                    .ToLowerInvariant();

                // A trailing dot or an empty label ("com.", "a..com", ".") would slip past the
                // public-suffix and single-label checks below; ignore the cookie (#771).
                if (HasEmptyLabel(normalizedDomain))
                    return false;

                // RFC 6265 5.1.2: compare in A-label form like the host; a value with no A-label
                // form cannot domain-match any host, so the cookie is ignored (#765).
                if (!TryToALabels(normalizedDomain, out normalizedDomain) || HasEmptyLabel(normalizedDomain))
                    return false;

                if (isIpHost)
                {
                    // RFC 6265 5.1.3: an IP address only domain-matches the identical string,
                    // so the cookie stays bound to exactly this host.
                    if (!string.Equals(normalizedDomain.Trim('[', ']'), host.Trim('[', ']'), StringComparison.Ordinal))
                        return false;

                    hasDomainAttribute = true;
                }
                else if (IsPublicSuffix(normalizedDomain, isPublicSuffix))
                {
                    // RFC 6265 5.3 step 5: a public-suffix Domain equal to the request host
                    // degrades to a host-only cookie; any other public suffix is rejected.
                    if (!string.Equals(normalizedDomain, host, StringComparison.Ordinal))
                        return false;
                }
                else
                {
                    if (!DomainMatches(host, normalizedDomain, hostOnly: false))
                        return false;

                    domain = normalizedDomain;
                    hostOnly = false;
                    hasDomainAttribute = true;
                }
            }

            // RFC 6265 section 5.3 step 3: the last valid Max-Age wins over every Expires.
            if (maxAgeSeconds.HasValue)
            {
                // 5.2.2: delta-seconds <= 0 means the earliest representable time, i.e. expired.
                expiresUtc = maxAgeSeconds.Value <= 0 ? nowUtc : AddSecondsClamped(nowUtc, maxAgeSeconds.Value);
            }

            if (expiresUtc.HasValue && expiresUtc.Value <= nowUtc)
                shouldDelete = true;

            if (secure && !string.Equals(requestUri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
                return false;

            // RFC 6265bis 4.1.3 / 5.7: cookie name prefixes (case-insensitive).
            if (name.StartsWith("__Secure-", StringComparison.OrdinalIgnoreCase) && !secure)
                return false;

            if (name.StartsWith("__Host-", StringComparison.OrdinalIgnoreCase) &&
                (!secure || hasDomainAttribute || !hostOnly || !hasPathAttribute || !string.Equals(path, "/", StringComparison.Ordinal)))
            {
                return false;
            }

            path = NormalizePath(path);
            cookie = new CookieRecord
            {
                Key = BuildCookieKey(name, domain, path),
                Name = name,
                Value = value,
                Domain = domain,
                HostOnly = hostOnly,
                Path = path,
                ExpiresAtUtc = expiresUtc,
                Secure = secure,
                HttpOnly = httpOnly,
                SameSite = sameSite,
                CreatedAtUtc = nowUtc,
                LastAccessedTicks = nowUtc.Ticks
            };

            return true;
        }

        // Stores a record whose LimitGroup is set. RFC 6265 section 5.3 step 11.3: a replacement keeps
        // the creation-time of the cookie it replaces, so the 5.4 header order does not change on
        // refresh. The caller swept expired cookies, so only a live cookie passes its time on.
        private void StoreUnsafe(CookieRecord cookie)
        {
            if (_cookies.TryGetValue(cookie.Key, out var replaced))
            {
                cookie.CreatedAtUtc = replaced.CreatedAtUtc;
                cookie.Slot = replaced.Slot;
            }
            else
            {
                cookie.Slot = _freeSlots.Count > 0 ? _freeSlots.Pop() : _cookies.Count;
            }

            _cookies[cookie.Key] = cookie;

            var domain = new DomainTail(cookie.Domain);
            if (!_cookiesByDomain.TryGetValue(domain, out var cookies))
            {
                cookies = new List<CookieRecord>();
                _cookiesByDomain.Add(domain, cookies);
            }

            cookie.DomainIndex = cookies.Count;
            cookies.Add(cookie);
            _limitGroupCounts.TryGetValue(cookie.LimitGroup, out var groupCount);
            _limitGroupCounts[cookie.LimitGroup] = groupCount + 1;

            // After the new record is in, so a list that holds only this cookie is not dropped.
            if (replaced != null)
                RemoveFromIndexUnsafe(replaced);

            if (cookie.ExpiresAtUtc.HasValue)
                _earliestExpiryTicks = Math.Min(_earliestExpiryTicks, cookie.ExpiresAtUtc.Value.Ticks);
        }

        private bool RemoveUnsafe(string key)
        {
            if (!_cookies.Remove(key, out var removed))
                return false;

            _freeSlots.Push(removed.Slot);
            RemoveFromIndexUnsafe(removed);
            return true;
        }

        private void RemoveFromIndexUnsafe(CookieRecord cookie)
        {
            var domain = new DomainTail(cookie.Domain);
            var cookies = _cookiesByDomain[domain];
            int last = cookies.Count - 1;
            var moved = cookies[last];
            cookies[cookie.DomainIndex] = moved;
            moved.DomainIndex = cookie.DomainIndex;
            cookies.RemoveAt(last);
            if (last == 0)
                _cookiesByDomain.Remove(domain);

            int groupCount = _limitGroupCounts[cookie.LimitGroup] - 1;
            if (groupCount == 0)
                _limitGroupCounts.Remove(cookie.LimitGroup);
            else
                _limitGroupCounts[cookie.LimitGroup] = groupCount;
        }

        // GetLimitGroup, resolved once per distinct domain of one call.
        private static string ResolveLimitGroup(
            ref Dictionary<string, string> limitGroups,
            string domain,
            bool isIpHost,
            Func<string, bool> isPublicSuffix)
        {
            limitGroups ??= new Dictionary<string, string>(StringComparer.Ordinal);
            if (!limitGroups.TryGetValue(domain, out var limitGroup))
            {
                limitGroup = GetLimitGroup(domain, isIpHost, isPublicSuffix);
                limitGroups[domain] = limitGroup;
            }

            return limitGroup;
        }

        // Brings the jar back within its limits after a call stored cookies of the given groups (the
        // values of the ResolveLimitGroup memo; null when it stored none). Every other group is within
        // its limit since the call that last stored into it.
        private void EnforceLimitsUnsafe(Dictionary<string, string> storedLimitGroups)
        {
            // RFC 6265 section 5.3: expired cookies go first (the caller swept them and stores only
            // live ones), then the excess cookies of a domain that holds more than its share, and only
            // then any cookie to meet the total limit.
            // Trimming per domain first keeps one site from evicting every other site's cookies.
            // The per-domain count groups by registrable domain (LimitGroup) so a response cannot
            // multiply its share by setting cookies on every parent domain of a deep host.
            if (AnyOverDomainLimitUnsafe(storedLimitGroups))
            {
                // One scan however many groups are over.
                var overLimit = new Dictionary<string, List<CookieRecord>>(StringComparer.Ordinal);
                _recordVisits += _cookies.Count;
                foreach (var cookie in _cookies.Values)
                {
                    int count = _limitGroupCounts[cookie.LimitGroup];
                    if (count <= _maxCookiesPerDomain)
                        continue;

                    if (!overLimit.TryGetValue(cookie.LimitGroup, out var group))
                    {
                        group = new List<CookieRecord>(count);
                        overLimit.Add(cookie.LimitGroup, group);
                    }

                    group.Add(cookie);
                }

                foreach (var pair in overLimit)
                    EvictLeastRecentlyUsedUnsafe(pair.Value, pair.Value.Count - _maxCookiesPerDomain);
            }

            if (_cookies.Count > _maxTotalCookies)
            {
                _recordVisits += _cookies.Count;
                EvictLeastRecentlyUsedUnsafe(new List<CookieRecord>(_cookies.Values), _cookies.Count - _maxTotalCookies);
            }
        }

        private bool AnyOverDomainLimitUnsafe(Dictionary<string, string> limitGroups)
        {
            if (limitGroups == null)
                return false;

            foreach (var pair in limitGroups)
            {
                if (_limitGroupCounts.TryGetValue(pair.Value, out var count) && count > _maxCookiesPerDomain)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Removes the <paramref name="count"/> least recently used of <paramref name="candidates"/>:
        /// last access, then creation time, then key, so the order is deterministic. One sort per call
        /// instead of a scan per evicted cookie.
        /// </summary>
        private void EvictLeastRecentlyUsedUnsafe(List<CookieRecord> candidates, int count)
        {
            candidates.Sort(LeastRecentlyUsedFirst);
            for (int i = 0; i < count; i++)
                RemoveUnsafe(candidates[i].Key);
        }

        private static int CompareLeastRecentlyUsedFirst(CookieRecord x, CookieRecord y)
        {
            int byAccess = x.LastAccessedTicks.CompareTo(y.LastAccessedTicks);
            if (byAccess != 0)
                return byAccess;

            int byCreation = x.CreatedAtUtc.CompareTo(y.CreatedAtUtc);
            if (byCreation != 0)
                return byCreation;

            return string.CompareOrdinal(x.Key, y.Key);
        }

        /// <summary>
        /// Whether <paramref name="first"/> and <paramref name="second"/> are same-site (RFC 6265bis
        /// section 5.2, HTML "same site"): the same scheme and the same registrable domain, an IP
        /// literal or a host that is itself a public suffix comparing as the whole host. The
        /// registrable domain comes from the registered Public Suffix List (#772), else the built-in
        /// fallback list: the predicate of a jar created without its own. A host with no A-label
        /// form is never same-site. Used for the redirect chain's cross-site flag (#801).
        /// </summary>
        internal static bool IsSameSite(Uri first, Uri second)
        {
            if (first == null || second == null || !first.IsAbsoluteUri || !second.IsAbsoluteUri)
                return false;

            if (!string.Equals(first.Scheme, second.Scheme, StringComparison.OrdinalIgnoreCase))
                return false;

            if (!TryGetCanonicalHost(first, out var firstHost) || !TryGetCanonicalHost(second, out var secondHost))
                return false;

            if (string.Equals(firstHost, secondHost, StringComparison.Ordinal))
                return true;

            var isPublicSuffix = Volatile.Read(ref s_registeredPublicSuffixList);
            return string.Equals(
                GetLimitGroup(firstHost, IsIpHost(first), isPublicSuffix),
                GetLimitGroup(secondHost, IsIpHost(second), isPublicSuffix),
                StringComparison.Ordinal);
        }

        private static bool IsIpHost(Uri uri)
        {
            return uri.HostNameType == UriHostNameType.IPv4 || uri.HostNameType == UriHostNameType.IPv6;
        }

        /// <summary>
        /// The group a cookie counts against for the per-domain limit: the registrable domain
        /// (public suffix plus one label) of <paramref name="domain"/>, found with the same
        /// public-suffix check that scopes <c>Domain</c> attributes (<paramref name="isPublicSuffix"/>,
        /// the jar's resolved predicate; null means the built-in fallback list). An IP literal, or a
        /// domain that is itself a public suffix (a host-only cookie on a single-label or suffix
        /// host), groups by the exact domain.
        /// </summary>
        internal static string GetLimitGroup(string domain, bool isIpHost, Func<string, bool> isPublicSuffix)
        {
            if (isIpHost || string.IsNullOrEmpty(domain))
                return domain;

            int dot = domain.LastIndexOf('.');
            if (dot < 0)
                return domain;

            // Walk the tails from the shortest ("com") to the whole domain. The registrable domain
            // is the longest public-suffix tail plus the label before it. Normalized domains have
            // no leading dot and no empty label, so a tail that does not start at 0 starts at >= 2.
            string group = domain;
            int tailStart = dot + 1;
            while (true)
            {
                int longerTailStart = tailStart >= 2 ? domain.LastIndexOf('.', tailStart - 2) + 1 : 0;
                if (IsPublicSuffix(domain.Substring(tailStart), isPublicSuffix))
                    group = tailStart == 0 ? domain : domain.Substring(longerTailStart);

                if (tailStart == 0)
                    break;

                tailStart = longerTailStart;
            }

            return group;
        }

        private void RemoveExpiredUnsafe(DateTime nowUtc)
        {
            if (nowUtc.Ticks < _earliestExpiryTicks)
                return;

            List<CookieRecord> expired = null;
            long earliestExpiryTicks = long.MaxValue;
            _recordVisits += _cookies.Count;
            foreach (var cookie in _cookies.Values)
            {
                if (!cookie.ExpiresAtUtc.HasValue)
                    continue;

                if (cookie.ExpiresAtUtc.Value <= nowUtc)
                    (expired ??= new List<CookieRecord>()).Add(cookie);
                else
                    earliestExpiryTicks = Math.Min(earliestExpiryTicks, cookie.ExpiresAtUtc.Value.Ticks);
            }

            _earliestExpiryTicks = earliestExpiryTicks;
            if (expired == null)
                return;

            for (int i = 0; i < expired.Count; i++)
                RemoveUnsafe(expired[i].Key);
        }

        private static bool DomainMatches(string host, string cookieDomain, bool hostOnly)
        {
            if (hostOnly)
                return string.Equals(host, cookieDomain, StringComparison.Ordinal);

            if (string.Equals(host, cookieDomain, StringComparison.Ordinal))
                return true;

            if (host.Length <= cookieDomain.Length)
                return false;

            int suffixStart = host.Length - cookieDomain.Length;
            return host[suffixStart - 1] == '.'
                   && host.EndsWith(cookieDomain, StringComparison.Ordinal);
        }

        private static bool PathMatches(string requestPath, string cookiePath)
        {
            if (requestPath == null)
                requestPath = "/";
            if (cookiePath == null)
                cookiePath = "/";

            if (string.Equals(requestPath, cookiePath, StringComparison.Ordinal))
                return true;

            if (!requestPath.StartsWith(cookiePath, StringComparison.Ordinal))
                return false;

            if (cookiePath.EndsWith("/", StringComparison.Ordinal))
                return true;

            return requestPath.Length > cookiePath.Length && requestPath[cookiePath.Length] == '/';
        }

        private static bool SameSiteAllows(CookieSameSite sameSite, HttpMethod method, bool isCrossSiteRequest)
        {
            if (!isCrossSiteRequest)
                return true;

            if (sameSite == CookieSameSite.Strict)
                return false;

            if (sameSite == CookieSameSite.Lax)
                return method == HttpMethod.GET || method == HttpMethod.HEAD || method == HttpMethod.OPTIONS;

            return true;
        }

        private static string BuildCookieKey(string name, string domain, string path)
        {
            return name + "|" + domain + "|" + path;
        }

        private static string NormalizeDomain(string domain)
        {
            return domain?.Trim().TrimStart('.').ToLowerInvariant() ?? string.Empty;
        }

        // A caller-supplied domain (GetDomainCount, Remove) in the A-label form stored cookies use;
        // a name without one is compared as given (it matches no stored cookie).
        private static string NormalizeLookupDomain(string domain)
        {
            var normalized = NormalizeDomain(domain);
            return TryToALabels(normalized, out var ascii) ? ascii : normalized;
        }

        /// <summary>
        /// The request host in the canonical form cookies are stored and matched under (RFC 6265
        /// section 5.1.2): lower case, an IDN as A-labels (<see cref="Uri.IdnHost"/>), an IP literal
        /// as <see cref="Uri.Host"/>. False when the host has no A-label form.
        /// </summary>
        private static bool TryGetCanonicalHost(Uri requestUri, out string host)
        {
            if (requestUri.HostNameType == UriHostNameType.IPv6)
            {
                host = NormalizeDomain(requestUri.Host);
                return true;
            }

            if (!WireHost.TryGetIdnHost(requestUri, out var idnHost))
            {
                host = null;
                return false;
            }

            // Unity Mono can return the Unicode form; TryToALabels converts it (as WireHost does).
            return TryToALabels(NormalizeDomain(idnHost), out host);
        }

        /// <summary>
        /// <paramref name="domain"/> (already lower-case) with every Unicode label converted to its
        /// A-label (RFC 5890 section 2.3.2.1); ASCII input is returned unchanged without allocating.
        /// False when IDNA rejects the name.
        /// </summary>
        private static bool TryToALabels(string domain, out string ascii)
        {
            ascii = domain;
            if (string.IsNullOrEmpty(domain))
                return true;

            bool isAscii = true;
            for (int i = 0; i < domain.Length; i++)
            {
                if (domain[i] > 0x7F)
                {
                    isAscii = false;
                    break;
                }
            }

            if (isAscii)
                return true;

            try
            {
                // IdnMapping instances are not documented as thread-safe: one per conversion (rare:
                // only Unicode names reach this line).
                ascii = new IdnMapping().GetAscii(domain).ToLowerInvariant();
                return true;
            }
            catch (ArgumentException)
            {
                ascii = null;
                return false;
            }
        }

        private static string NormalizePath(string path)
        {
            if (string.IsNullOrEmpty(path))
                return "/";

            if (path[0] != '/')
                return "/";

            return path;
        }

        private static string BuildCookieHeader(List<CookieRecord> matches)
        {
            if (matches == null || matches.Count == 0)
                return null;

            var sb = new StringBuilder(matches.Count * 24);
            for (int i = 0; i < matches.Count; i++)
            {
                if (i > 0)
                    sb.Append("; ");

                sb.Append(matches[i].Name);
                sb.Append('=');
                sb.Append(matches[i].Value);
            }

            return sb.ToString();
        }

        private static string DefaultPath(string absolutePath)
        {
            if (string.IsNullOrEmpty(absolutePath) || absolutePath[0] != '/')
                return "/";

            int lastSlash = absolutePath.LastIndexOf('/');
            if (lastSlash <= 0)
                return "/";

            return absolutePath.Substring(0, lastSlash);
        }

        private static CookieSameSite ParseSameSite(string value)
        {
            if (string.Equals(value, "Lax", StringComparison.OrdinalIgnoreCase))
                return CookieSameSite.Lax;
            if (string.Equals(value, "Strict", StringComparison.OrdinalIgnoreCase))
                return CookieSameSite.Strict;
            if (string.Equals(value, "None", StringComparison.OrdinalIgnoreCase))
                return CookieSameSite.None;
            return CookieSameSite.Unspecified;
        }

        // The inverse of ParseSameSite; an undefined value gives an empty attribute, which parses as
        // Unspecified.
        private static string SameSiteAttributeValue(CookieSameSite sameSite)
        {
            switch (sameSite)
            {
                case CookieSameSite.Lax:
                    return "Lax";
                case CookieSameSite.Strict:
                    return "Strict";
                case CookieSameSite.None:
                    return "None";
                default:
                    return string.Empty;
            }
        }

        // The override an obsolete overload passed (#1457), else the jar's clock (the internal
        // constructor's test seam, #768), else the current time; one value per public call.
        private DateTime ResolveUtcNow(DateTime? utcNowOverride)
        {
            if (!utcNowOverride.HasValue && _utcNow == null)
                return DateTime.UtcNow;

            return ToUtc(utcNowOverride ?? _utcNow());
        }

        // An unspecified kind means UTC; local time is converted.
        internal static DateTime ToUtc(DateTime value)
        {
            if (value.Kind == DateTimeKind.Utc)
                return value;

            if (value.Kind == DateTimeKind.Unspecified)
                return DateTime.SpecifyKind(value, DateTimeKind.Utc);

            return value.ToUniversalTime();
        }

        private bool ShadowsSecureCookieUnsafe(CookieRecord candidate)
        {
            // Both directions: a subdomain of the candidate's domain overlaps it too, so the check
            // compares every stored domain, but looks only at the cookies of those that overlap.
            foreach (var pair in _cookiesByDomain)
            {
                var domain = pair.Key.Text;
                if (!DomainMatches(domain, candidate.Domain, hostOnly: false)
                    && !DomainMatches(candidate.Domain, domain, hostOnly: false))
                {
                    continue;
                }

                _recordVisits += pair.Value.Count;
                foreach (var existing in pair.Value)
                {
                    if (existing.Secure
                        && string.Equals(existing.Name, candidate.Name, StringComparison.Ordinal)
                        && PathMatches(candidate.Path, existing.Path))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// RFC 6265 section 5.3 step 5: whether <paramref name="normalizedDomain"/> (lower case,
        /// A-labels) is a public suffix. With <paramref name="isPublicSuffix"/> (the caller's
        /// predicate or the registered Public Suffix List, #772) that predicate decides; a domain
        /// with an empty or a single label is a public suffix either way (the list's implicit "*"
        /// rule). Without it the built-in fallback list decides.
        /// </summary>
        private static bool IsPublicSuffix(string normalizedDomain, Func<string, bool> isPublicSuffix)
        {
            if (isPublicSuffix == null)
                return IsRejectedPublicSuffix(normalizedDomain);

            if (HasEmptyLabel(normalizedDomain) || normalizedDomain.IndexOf('.') < 0)
                return true;

            return isPublicSuffix(normalizedDomain);
        }

        private static bool IsRejectedPublicSuffix(string normalizedDomain)
        {
            if (HasEmptyLabel(normalizedDomain))
                return true;

            var labels = normalizedDomain.Split('.');
            if (labels.Length < 2)
                return true;

            if (KnownMultiLabelPublicSuffixes.Contains(normalizedDomain))
                return true;

            if (labels.Length == 2
                && labels[1].Length == 2
                && CommonSecondLevelPublicSuffixes.Contains(labels[0]))
            {
                return true;
            }

            return false;
        }

        /// <summary>
        /// True for an empty domain or one with an empty label: a leading or trailing dot, or two
        /// consecutive dots.
        /// </summary>
        private static bool HasEmptyLabel(string domain)
        {
            if (string.IsNullOrEmpty(domain))
                return true;

            if (domain[0] == '.' || domain[domain.Length - 1] == '.')
                return true;

            return domain.IndexOf("..", StringComparison.Ordinal) >= 0;
        }

        private static bool ContainsForbiddenControlCharacter(string value)
        {
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if ((c < 0x20 && c != '\t') || c == 0x7F)
                    return true;
            }

            return false;
        }

        private static bool ContainsNonLatin1Character(string value)
        {
            for (int i = 0; i < value.Length; i++)
            {
                if (value[i] > 0xFF)
                    return true;
            }

            return false;
        }

        private const string CookieDateMonths = "janfebmaraprmayjunjulaugsepoctnovdec";

        /// <summary>
        /// Parses a cookie-date with the RFC 6265 section 5.1.1 algorithm: the first time, day-of-month,
        /// month and year tokens are taken in any order and every other token (weekday, zone) is
        /// ignored. Culture-independent and allocation-free. The result is UTC.
        /// </summary>
        internal static bool TryParseCookieDate(string value, out DateTime utc)
        {
            utc = default;
            if (string.IsNullOrEmpty(value))
                return false;

            bool foundTime = false, foundDayOfMonth = false, foundMonth = false, foundYear = false;
            int hour = 0, minute = 0, second = 0, dayOfMonth = 0, month = 0, year = 0;

            int i = 0;
            int length = value.Length;
            while (i < length)
            {
                while (i < length && IsCookieDateDelimiter(value[i]))
                    i++;

                int start = i;
                while (i < length && !IsCookieDateDelimiter(value[i]))
                    i++;

                int end = i;
                if (end == start)
                    break;

                if (!foundTime && TryMatchCookieTime(value, start, end, out hour, out minute, out second))
                {
                    foundTime = true;
                    continue;
                }

                if (!foundDayOfMonth && TryMatchCookieDigits(value, start, end, 1, 2, out dayOfMonth))
                {
                    foundDayOfMonth = true;
                    continue;
                }

                if (!foundMonth && TryMatchCookieMonth(value, start, end, out month))
                {
                    foundMonth = true;
                    continue;
                }

                if (!foundYear && TryMatchCookieDigits(value, start, end, 2, 4, out year))
                    foundYear = true;
            }

            if (!foundTime || !foundDayOfMonth || !foundMonth || !foundYear)
                return false;

            if (year >= 70 && year <= 99)
                year += 1900;
            else if (year >= 0 && year <= 69)
                year += 2000;

            if (dayOfMonth < 1 || dayOfMonth > 31 || year < 1601 || hour > 23 || minute > 59 || second > 59)
                return false;

            if (dayOfMonth > DateTime.DaysInMonth(year, month))
                return false;

            utc = new DateTime(year, month, dayOfMonth, hour, minute, second, DateTimeKind.Utc);
            return true;
        }

        // delimiter = %x09 / %x20-2F / %x3B-40 / %x5B-60 / %x7B-7E
        private static bool IsCookieDateDelimiter(char c)
        {
            return c == '\t'
                   || (c >= 0x20 && c <= 0x2F)
                   || (c >= 0x3B && c <= 0x40)
                   || (c >= 0x5B && c <= 0x60)
                   || (c >= 0x7B && c <= 0x7E);
        }

        private static bool IsAsciiDigit(char c)
        {
            return c >= '0' && c <= '9';
        }

        // n*mDIGIT ( non-digit *OCTET )
        private static bool TryMatchCookieDigits(string s, int start, int end, int minDigits, int maxDigits, out int number)
        {
            number = 0;
            int i = start;
            while (i < end && i - start < maxDigits && IsAsciiDigit(s[i]))
            {
                number = (number * 10) + (s[i] - '0');
                i++;
            }

            if (i - start < minDigits)
                return false;

            return i == end || !IsAsciiDigit(s[i]);
        }

        // time = hms-time ( non-digit *OCTET ); hms-time = time-field ":" time-field ":" time-field
        private static bool TryMatchCookieTime(string s, int start, int end, out int hour, out int minute, out int second)
        {
            minute = 0;
            second = 0;
            int i = start;
            if (!TryReadCookieTimeField(s, ref i, end, out hour) || i >= end || s[i] != ':')
                return false;

            i++;
            if (!TryReadCookieTimeField(s, ref i, end, out minute) || i >= end || s[i] != ':')
                return false;

            i++;
            if (!TryReadCookieTimeField(s, ref i, end, out second))
                return false;

            return i == end || !IsAsciiDigit(s[i]);
        }

        // time-field = 1*2DIGIT
        private static bool TryReadCookieTimeField(string s, ref int i, int end, out int field)
        {
            field = 0;
            int start = i;
            while (i < end && i - start < 2 && IsAsciiDigit(s[i]))
            {
                field = (field * 10) + (s[i] - '0');
                i++;
            }

            return i > start;
        }

        // month = ( "jan" / "feb" / ... / "dec" ) *OCTET, case-insensitive
        private static bool TryMatchCookieMonth(string s, int start, int end, out int month)
        {
            month = 0;
            if (end - start < 3)
                return false;

            char c0 = ToAsciiLower(s[start]);
            char c1 = ToAsciiLower(s[start + 1]);
            char c2 = ToAsciiLower(s[start + 2]);
            for (int m = 0; m < 12; m++)
            {
                int offset = m * 3;
                if (CookieDateMonths[offset] == c0
                    && CookieDateMonths[offset + 1] == c1
                    && CookieDateMonths[offset + 2] == c2)
                {
                    month = m + 1;
                    return true;
                }
            }

            return false;
        }

        private static char ToAsciiLower(char c)
        {
            return c >= 'A' && c <= 'Z' ? (char)(c + 32) : c;
        }

        /// <summary>
        /// RFC 6265 section 5.2.2: parses a Max-Age value of the form <c>-?DIGIT+</c> (no "+", no
        /// whitespace, at least one digit). A value too large for a long saturates: positive to
        /// <see cref="long.MaxValue"/> (the far future), negative to <see cref="long.MinValue"/> (expired).
        /// </summary>
        internal static bool TryParseMaxAge(string value, out long seconds)
        {
            seconds = 0;
            if (string.IsNullOrEmpty(value))
                return false;

            bool negative = value[0] == '-';
            int start = negative ? 1 : 0;
            if (start == value.Length)
                return false;

            long magnitude = 0;
            bool saturated = false;
            for (int i = start; i < value.Length; i++)
            {
                int digit = value[i] - '0';
                if (digit < 0 || digit > 9)
                    return false;

                if (!saturated)
                {
                    if (magnitude > (long.MaxValue - digit) / 10)
                        saturated = true;
                    else
                        magnitude = (magnitude * 10) + digit;
                }
            }

            if (saturated)
                seconds = negative ? long.MinValue : long.MaxValue;
            else
                seconds = negative ? -magnitude : magnitude;

            return true;
        }

        /// <summary>
        /// Now plus a positive number of seconds, or the last representable time when that does not fit. The
        /// range is checked first and in whole ticks: <see cref="DateTime.AddSeconds"/> takes a double, and not
        /// every IL2CPP target throws for one that is out of range (#1718).
        /// </summary>
        private static DateTime AddSecondsClamped(DateTime utcNow, long seconds)
        {
            long secondsLeft = (DateTime.MaxValue.Ticks - utcNow.Ticks) / TimeSpan.TicksPerSecond;
            return seconds > secondsLeft
                ? DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc)
                : utcNow.AddTicks(seconds * TimeSpan.TicksPerSecond);
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(CookieJar));
        }
    }
}
