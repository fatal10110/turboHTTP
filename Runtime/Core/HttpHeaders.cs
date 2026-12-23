#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Core
{
    /// <summary>
    /// Case-insensitive HTTP header collection with multi-value support.
    /// Per RFC 9110 Section 5.3, multiple header field lines with the same name
    /// can be combined with comma separation, except for Set-Cookie (RFC 6265).
    /// </summary>
    /// <remarks>
    /// <para>Every collection validates the fields it is given (#522): a name must be an RFC 9110
    /// Section 5.1 token and a value may not contain CR, LF or NUL (RFC 9110 Section 5.5). The headers
    /// of a <see cref="UHttpRequest"/> apply the full request-field rule (see <see cref="Set"/>).</para>
    /// <para><see cref="GetValues"/> and <see cref="Names"/> return read-only snapshots: a later change
    /// to the collection never changes a list already returned, and enumerating one while the
    /// collection changes is safe.</para>
    /// <para>Not thread-safe for writers: one owner mutates a collection. Once it is no longer
    /// mutated, any number of threads may read it concurrently.</para>
    /// </remarks>
    public class HttpHeaders : IEnumerable<KeyValuePair<string, string>>
    {
        /// <summary>
        /// A frozen, empty instance of <see cref="HttpHeaders"/>.
        /// </summary>
        public static readonly HttpHeaders Empty = new HttpHeaders(true);

        private static readonly char[] ForbiddenValueChars = { '\r', '\n', '\0' };

        private readonly Dictionary<string, FieldValues> _headers;
        private readonly bool _frozen;
        private readonly bool _requestFields;

        // Snapshot of the names, built on the first Names read after the set of names changed.
        // Readers may build it concurrently, so it is published with Volatile; the single writer
        // clears it whenever a name is added or removed.
        private FieldList _names;

        /// <summary>Creates empty headers with case-insensitive names.</summary>
        public HttpHeaders() : this(false)
        {
        }

        /// <summary>Parses an HTTP-date in any of the three formats of RFC 9110 section 5.6.7. Anything else,
        /// including null, returns false.</summary>
        /// <remarks>
        /// For header fields such as <c>Retry-After</c>, <c>Date</c>, <c>Expires</c> and <c>Last-Modified</c>. Reads
        /// <c>Sun, 06 Nov 1994 08:49:37 GMT</c> and the obsolete <c>Sunday, 06-Nov-94 08:49:37 GMT</c> and
        /// <c>Sun Nov  6 08:49:37 1994</c>, with optional spaces and tabs around them. A two-digit year more than 50
        /// years in the future is read as the most recent past year with the same last two digits.
        /// </remarks>
        /// <param name="value">The field value.</param>
        /// <param name="date">The parsed date in UTC, or <c>default</c> when the result is false.</param>
        public static bool TryParseHttpDate(string value, out DateTimeOffset date)
        {
            return HttpDate.TryParse(value, out date);
        }

        internal HttpHeaders(bool frozen)
            : this(frozen, requestFields: false)
        {
        }

        /// <summary>
        /// Creates empty headers with room for <paramref name="capacity"/> names, so filling them does not
        /// regrow the storage. Pass only a count that is already bounded (field lines already parsed).
        /// </summary>
        internal HttpHeaders(int capacity)
            : this(frozen: false, requestFields: false, capacity)
        {
        }

        private HttpHeaders(bool frozen, bool requestFields, int capacity = 0)
        {
            _headers = new Dictionary<string, FieldValues>(capacity, StringComparer.OrdinalIgnoreCase);
            _frozen = frozen;
            _requestFields = requestFields;
        }

        /// <summary>
        /// True for the collection a <see cref="UHttpRequest"/> owns (#573): <see cref="Set"/>,
        /// <see cref="Add"/> and the indexer throw <see cref="ArgumentException"/> at the call site
        /// for a field that may not be sent (<see cref="HttpFieldSyntax.ValidateRequestField"/>).
        /// Other collections (response headers, trailers, caller-built sets) reject only a non-token
        /// name and a CR, LF or NUL in a value (#522), so received obs-text and whitespace are kept;
        /// what they hold is validated in full when it is copied into a request.
        /// </summary>
        internal bool ValidatesRequestFields => _requestFields;

        /// <summary>Creates an empty collection that validates every field it is given as a request field.</summary>
        internal static HttpHeaders CreateRequestFields()
        {
            return new HttpHeaders(frozen: false, requestFields: true);
        }

        /// <summary>
        /// Creates a request-field collection holding a copy of <paramref name="source"/> (null:
        /// empty). Throws <see cref="ArgumentException"/> for the first invalid field.
        /// </summary>
        internal static HttpHeaders CreateRequestFields(HttpHeaders source)
        {
            var headers = new HttpHeaders(frozen: false, requestFields: true, source?.Count ?? 0);
            headers.ReplaceWithRequestFields(source);
            return headers;
        }

        /// <summary>
        /// Replaces every field of this collection with a copy of <paramref name="source"/> (null:
        /// clears it). Every field of <paramref name="source"/> is validated first (skipped when it
        /// is itself a request-field collection), so an invalid field throws
        /// <see cref="ArgumentException"/> and leaves this collection unchanged.
        /// </summary>
        internal void ReplaceWithRequestFields(HttpHeaders source)
        {
            ThrowIfFrozen();
            if (ReferenceEquals(source, this))
                return;

            if (source != null && !source._requestFields)
                ValidateRequestFields(source);

            _headers.Clear();
            InvalidateNames();
            if (source == null)
                return;

            foreach (var kvp in source._headers)
                _headers[kvp.Key] = kvp.Value.Share();
        }

        /// <summary>
        /// Appends a copy of every value of <paramref name="source"/> to this collection, keeping the
        /// values already here (<see cref="Add"/> per value). Every field of <paramref name="source"/> is
        /// validated first (skipped when it is itself a request-field collection), so an invalid field
        /// throws <see cref="ArgumentException"/> and leaves this collection unchanged. Null or this
        /// collection itself: nothing changes.
        /// </summary>
        internal void AddRequestFields(HttpHeaders source)
        {
            ThrowIfFrozen();
            if (source == null || ReferenceEquals(source, this))
                return;

            if (!source._requestFields)
                ValidateRequestFields(source);

            foreach (var kvp in source._headers)
            {
                if (_headers.TryGetValue(kvp.Key, out var values))
                {
                    _headers[kvp.Key] = values.AppendRange(kvp.Value);
                }
                else
                {
                    _headers[kvp.Key] = kvp.Value.Share();
                    InvalidateNames();
                }
            }
        }

        /// <summary>
        /// Test seam: adds a field with no validation at all, so transport tests can prove the
        /// transport's last-line check still rejects a field that reached it. No production caller.
        /// </summary>
        internal void AddUnvalidatedForTesting(string name, string value)
        {
            ThrowIfFrozen();
            AppendValue(name, value ?? string.Empty);
        }

        private static void ValidateRequestFields(HttpHeaders source)
        {
            foreach (var kvp in source._headers)
            {
                HttpFieldSyntax.ValidateRequestFieldName(kvp.Key);
                var values = kvp.Value;
                for (int i = 0; i < values.Count; i++)
                    HttpFieldSyntax.ValidateRequestFieldValue(kvp.Key, values[i]);
            }
        }

        private void ValidateField(string name, string value)
        {
            if (_requestFields)
            {
                HttpFieldSyntax.ValidateRequestField(name, value);
                return;
            }

            // RFC 9110 Sections 5.1 and 5.5 (#522): a name that is not a token or a CR/LF/NUL in a
            // value can never be a field line on either wire. Nothing else is checked here, so the
            // obs-text and whitespace a peer may send survive in response headers and trailers.
            HttpFieldSyntax.ValidateRequestFieldName(name);
            if (string.IsNullOrEmpty(value))
                return;

            int invalid = value.IndexOfAny(ForbiddenValueChars);
            if (invalid >= 0)
            {
                throw new ArgumentException(
                    $"Header value for '{name}' contains an invalid character (U+{(int)value[invalid]:X4} " +
                    $"at index {invalid}); CR, LF and NUL are not allowed in a field value (RFC 9110 Section 5.5).",
                    nameof(value));
            }
        }

        /// <summary>
        /// Set a header, replacing all existing values for that name.
        /// </summary>
        /// <exception cref="ArgumentException">The name is null, empty or not an RFC 9110 token, or the
        /// value contains CR, LF or NUL; for the headers of a <see cref="UHttpRequest"/>, also a value that
        /// is not a valid field value (control characters other than HTAB, DEL, characters above U+00FF,
        /// or leading/trailing whitespace). The message never contains the value.</exception>
        public void Set(string name, string value)
        {
            ThrowIfFrozen();
            ValidateField(name, value);

            int count = _headers.Count;
            _headers[name] = new FieldValues(value ?? string.Empty);
            if (_headers.Count != count)
                InvalidateNames();
        }

        /// <summary>
        /// Add a value to a header. If the header already exists, the value is appended.
        /// Use this for headers that support multiple values (e.g., Set-Cookie, Via).
        /// </summary>
        /// <exception cref="ArgumentException">As for <see cref="Set"/>.</exception>
        public void Add(string name, string value)
        {
            ThrowIfFrozen();
            ValidateField(name, value);
            AppendValue(name, value ?? string.Empty);
        }

        private void AppendValue(string name, string value)
        {
            if (_headers.TryGetValue(name, out var values))
            {
                var updated = values.Append(value);
                if (!updated.IsSameInstance(values))
                    _headers[name] = updated;
            }
            else
            {
                _headers[name] = new FieldValues(value);
                InvalidateNames();
            }
        }

        /// <summary>
        /// Get the first field line's value, or null if not present.
        /// </summary>
        /// <remarks>
        /// Use this for singleton fields (for example Content-Type, Content-Length, Location, ETag): any
        /// later field line with the same name is ignored. For list-based fields (for example
        /// Cache-Control, Vary, Content-Encoding, Accept), use <see cref="GetCombined"/> for the combined
        /// field value or <see cref="GetValues"/> for the individual field lines.
        /// </remarks>
        public string Get(string name)
        {
            return _headers.TryGetValue(name, out var values) ? values[0] : null;
        }

        /// <summary>
        /// Get the combined field value of a list-based field: every field line with this name, in the
        /// order received, joined with <c>", "</c> (RFC 9110 Section 5.3). Returns null if the field is
        /// not present; a single field line is returned unchanged.
        /// </summary>
        /// <remarks>
        /// Set-Cookie is refused: its field lines cannot be combined (RFC 9110 Section 5.3, RFC 6265
        /// Section 3), because a cookie value or an Expires attribute may itself contain a comma. Read
        /// Set-Cookie with <see cref="GetValues"/>. Empty field line values are kept as empty list
        /// elements, which list-based field parsers ignore (RFC 9110 Section 5.6.1).
        /// </remarks>
        /// <param name="name">The field name, matched case-insensitively.</param>
        /// <returns>The combined field value, or null if no field line with this name is present.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="name"/> is Set-Cookie.</exception>
        public string GetCombined(string name)
        {
            if (name == null)
                throw new ArgumentNullException(nameof(name));
            if (string.Equals(name, "Set-Cookie", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    "Set-Cookie field lines cannot be combined (RFC 9110 Section 5.3); read them with GetValues.",
                    nameof(name));
            }

            return _headers.TryGetValue(name, out var values) ? values.Join(", ") : null;
        }

        /// <summary>
        /// Get all values for a header name, in insertion order.
        /// Returns an empty list if the header is not present.
        /// </summary>
        /// <remarks>
        /// The list is a read-only snapshot (#522): it cannot be cast to a mutable list, and a later
        /// <see cref="Set"/>, <see cref="Add"/>, <see cref="Remove"/> or <see cref="Clear"/> does not
        /// change it. For a name with one value (which is stored without a list) each call allocates one
        /// small list object; use <see cref="Get"/> when the first value is enough. For a name with several
        /// values it allocates nothing, and the next <see cref="Add"/> for the same name copies them once.
        /// </remarks>
        public IReadOnlyList<string> GetValues(string name)
        {
            if (_headers.TryGetValue(name, out var values))
                return values.Snapshot();
            return Array.Empty<string>();
        }

        /// <summary>
        /// <see cref="GetValues"/> without allocating, for first-party readers: the stored values, or
        /// <c>default</c> (no values) when the header is not present. Not a snapshot: valid only until the
        /// collection changes.
        /// </summary>
        internal FieldValues GetFieldValues(string name)
        {
            return _headers.TryGetValue(name, out var values) ? values : default;
        }

        /// <summary>
        /// Check if a header exists.
        /// </summary>
        public bool Contains(string name)
        {
            return _headers.ContainsKey(name);
        }

        /// <summary>
        /// Remove a header (all values).
        /// </summary>
        public bool Remove(string name)
        {
            ThrowIfFrozen();
            if (!_headers.Remove(name))
                return false;

            InvalidateNames();
            return true;
        }

        /// <summary>
        /// Get all header names, each once, with the casing it was first added with.
        /// </summary>
        /// <remarks>
        /// A read-only snapshot (#522): enumerating it while the collection is changed (for example
        /// removing each name in turn) is safe, and it does not show names added or removed after it
        /// was taken. It is built once per change to the set of names and shared until the next one.
        /// </remarks>
        public IEnumerable<string> Names
        {
            get
            {
                var names = Volatile.Read(ref _names);
                if (names != null)
                    return names;

                if (_headers.Count == 0)
                    return Array.Empty<string>();

                var keys = new string[_headers.Count];
                _headers.Keys.CopyTo(keys, 0);
                names = FieldList.Snapshot(keys);
                Volatile.Write(ref _names, names);
                return names;
            }
        }

        /// <summary>
        /// Remove all headers.
        /// </summary>
        public void Clear()
        {
            ThrowIfFrozen();
            _headers.Clear();
            InvalidateNames();
        }

        /// <summary>
        /// Get the number of distinct header names.
        /// </summary>
        public int Count => _headers.Count;

        /// <summary>
        /// Create a deep copy of this header collection.
        /// </summary>
        /// <remarks>
        /// The copy is never frozen and validates what it is given exactly as this collection does: a
        /// copy of the headers of a <see cref="UHttpRequest"/> keeps the request-field rule (#522). The
        /// two collections are independent; their values are copied on the first change to a name.
        /// </remarks>
        public HttpHeaders Clone() => Copy(frozen: false);

        /// <summary>
        /// This collection when it is frozen, else a frozen copy: a writer gets <see cref="InvalidOperationException"/>,
        /// so one instance can be shared by any number of readers (#488).
        /// </summary>
        internal HttpHeaders ToFrozen() => _frozen ? this : Copy(frozen: true);

        private HttpHeaders Copy(bool frozen)
        {
            var clone = new HttpHeaders(frozen, requestFields: _requestFields, _headers.Count);
            foreach (var kvp in _headers)
            {
                clone._headers[kvp.Key] = kvp.Value.Share();
            }
            return clone;
        }

        /// <summary>
        /// Enumerates headers as key-value pairs.
        /// Multi-value headers yield one item per value in insertion order.
        /// </summary>
        public IEnumerator<KeyValuePair<string, string>> GetEnumerator()
        {
            foreach (var pair in Pairs)
                yield return pair;
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }

        /// <summary>
        /// Each name once with its values, in the order of <see cref="Names"/>, without allocating (#819).
        /// Unlike <see cref="Names"/> this is a live view, not a snapshot: the collection must not change
        /// during the walk, and a <see cref="Field"/> is valid only until it changes.
        /// </summary>
        internal FieldEnumerable Fields => new FieldEnumerable(_headers);

        /// <summary>
        /// What <see cref="GetEnumerator"/> yields, without allocating: one pair per value. A live view, as
        /// <see cref="Fields"/>.
        /// </summary>
        internal PairEnumerable Pairs => new PairEnumerable(_headers);

        /// <summary>
        /// Indexer for convenient access: headers["Content-Type"]
        /// Gets the first value; sets replaces all values.
        /// </summary>
        public string this[string name]
        {
            get => Get(name);
            set => Set(name, value);
        }

        private void InvalidateNames()
        {
            Volatile.Write(ref _names, null);
        }

        private void ThrowIfFrozen()
        {
            if (_frozen)
            {
                throw new InvalidOperationException(
                    "Cannot modify a frozen HttpHeaders instance.");
            }
        }

        /// <summary>The <c>foreach</c> source of <see cref="Fields"/>.</summary>
        internal readonly struct FieldEnumerable
        {
            private readonly Dictionary<string, FieldValues> _headers;

            internal FieldEnumerable(Dictionary<string, FieldValues> headers)
            {
                _headers = headers;
            }

            public FieldEnumerator GetEnumerator() => new FieldEnumerator(_headers.GetEnumerator());
        }

        /// <summary>Walks the names of a collection. A mutable struct: keep it in a local.</summary>
        internal struct FieldEnumerator
        {
            private Dictionary<string, FieldValues>.Enumerator _entries;

            internal FieldEnumerator(Dictionary<string, FieldValues>.Enumerator entries)
            {
                _entries = entries;
            }

            public Field Current
            {
                get
                {
                    var entry = _entries.Current;
                    return new Field(entry.Key, entry.Value);
                }
            }

            public bool MoveNext() => _entries.MoveNext();
        }

        /// <summary>The <c>foreach</c> source of <see cref="Pairs"/>.</summary>
        internal readonly struct PairEnumerable
        {
            private readonly Dictionary<string, FieldValues> _headers;

            internal PairEnumerable(Dictionary<string, FieldValues> headers)
            {
                _headers = headers;
            }

            public PairEnumerator GetEnumerator() => new PairEnumerator(_headers.GetEnumerator());
        }

        /// <summary>Walks every value of a collection with its name. A mutable struct: keep it in a local.</summary>
        internal struct PairEnumerator
        {
            private Dictionary<string, FieldValues>.Enumerator _entries;
            private string _name;
            private FieldValues _values;
            private int _index;

            internal PairEnumerator(Dictionary<string, FieldValues>.Enumerator entries)
            {
                _entries = entries;
                _name = null;
                _values = default;
                _index = 0;
            }

            public KeyValuePair<string, string> Current =>
                new KeyValuePair<string, string>(_name, _values[_index]);

            public bool MoveNext()
            {
                if (++_index < _values.Count)
                    return true;

                if (!_entries.MoveNext())
                    return false;

                var entry = _entries.Current;
                _name = entry.Key;
                _values = entry.Value;
                _index = 0;
                return true;
            }
        }

        /// <summary>One name and its values, as walked by <see cref="Fields"/>.</summary>
        internal readonly struct Field
        {
            internal Field(string name, FieldValues values)
            {
                Name = name;
                Values = values;
            }

            /// <summary>The name, with the casing it was first added with.</summary>
            internal string Name { get; }

            /// <summary>The values in insertion order; at least one.</summary>
            internal FieldValues Values { get; }
        }

        /// <summary>
        /// The stored values of one name: a single value is held inline, two or more in a
        /// <see cref="FieldList"/> (#523). One reference wide, so an entry is as small as with a list alone.
        /// A stored instance holds at least one value; only <c>default</c> holds none.
        /// </summary>
        internal readonly struct FieldValues
        {
            // null (default), the single value as a string, or a FieldList.
            private readonly object _value;

            internal FieldValues(string value)
            {
                _value = value;
            }

            private FieldValues(FieldList list)
            {
                _value = list;
            }

            internal int Count => _value is FieldList list ? list.Count : _value == null ? 0 : 1;

            internal string this[int index]
            {
                get
                {
                    if (_value is FieldList list)
                        return list[index];
                    if (index != 0 || _value == null)
                        throw new ArgumentOutOfRangeException(nameof(index));
                    return (string)_value;
                }
            }

            /// <summary>
            /// How the values are held, for a reader that treats one value and several differently: the
            /// single value (<paramref name="lines"/> is null), or the list of two or more
            /// (<paramref name="value"/> is null). Both are null for <c>default</c>.
            /// </summary>
            internal void Read(out string value, out IReadOnlyList<string> lines)
            {
                value = _value as string;
                lines = _value as FieldList;
            }

            /// <summary>The same values for a second holder; a list becomes shared (never changed again).</summary>
            internal FieldValues Share()
            {
                (_value as FieldList)?.Share();
                return this;
            }

            /// <summary>A read-only list that later changes to the collection never affect.</summary>
            internal IReadOnlyList<string> Snapshot()
            {
                if (_value is FieldList list)
                    return list.Share();
                return new SingleValueList((string)_value);
            }

            /// <summary>These values followed by <paramref name="value"/>; the result replaces this instance.</summary>
            internal FieldValues Append(string value)
            {
                return AppendRange(new FieldValues(value));
            }

            /// <summary>These values followed by those of <paramref name="other"/>; the result replaces this instance.</summary>
            internal FieldValues AppendRange(FieldValues other)
            {
                var list = _value as FieldList ?? new FieldList((string)_value, 1 + other.Count);
                return new FieldValues(list.AppendRange(other));
            }

            /// <summary>True when both hold the same object, so storing one over the other changes nothing.</summary>
            internal bool IsSameInstance(FieldValues other) => ReferenceEquals(_value, other._value);

            internal string Join(string separator)
            {
                return _value is FieldList list ? list.Join(separator) : (string)_value;
            }
        }

        /// <summary>What <see cref="GetValues"/> returns for a single value. Immutable.</summary>
        private sealed class SingleValueList : IReadOnlyList<string>
        {
            private readonly string _value;

            internal SingleValueList(string value)
            {
                _value = value;
            }

            public int Count => 1;

            public string this[int index]
            {
                get
                {
                    if (index != 0)
                        throw new ArgumentOutOfRangeException(nameof(index));
                    return _value;
                }
            }

            public IEnumerator<string> GetEnumerator()
            {
                yield return _value;
            }

            IEnumerator IEnumerable.GetEnumerator()
            {
                return GetEnumerator();
            }
        }

        /// <summary>
        /// Two or more values of one name (or a names snapshot), copy-on-write. Once shared (handed out by
        /// <see cref="GetValues"/> or <see cref="Names"/>, or held by two collections after
        /// <see cref="Clone"/>) an instance is never changed again: <see cref="AppendRange"/> returns a
        /// private copy instead. Only the owning collection's single writer appends; the shared flag only
        /// ever goes from false to true, so concurrent readers setting it race benignly. Private, so no
        /// caller can reach a mutator by a cast.
        /// </summary>
        private sealed class FieldList : IReadOnlyList<string>
        {
            private string[] _items;
            private int _count;
            private bool _shared;

            /// <summary>A private list of one value with room for <paramref name="capacity"/>.</summary>
            internal FieldList(string value, int capacity)
            {
                _items = new string[capacity];
                _items[0] = value;
                _count = 1;
            }

            private FieldList(string[] items, int count, bool shared)
            {
                _items = items;
                _count = count;
                _shared = shared;
            }

            /// <summary>A shared, never-changing list over <paramref name="items"/>, which it now owns.</summary>
            internal static FieldList Snapshot(string[] items)
            {
                return new FieldList(items, items.Length, shared: true);
            }

            public int Count => _count;

            public string this[int index]
            {
                get
                {
                    if ((uint)index >= (uint)_count)
                        throw new ArgumentOutOfRangeException(nameof(index));
                    return _items[index];
                }
            }

            /// <summary>Marks this list as shared (never changed again) and returns it.</summary>
            internal FieldList Share()
            {
                if (!_shared)
                    _shared = true;
                return this;
            }

            /// <summary>Adds every value of <paramref name="other"/>; returns this list, or a private copy when this one is shared.</summary>
            internal FieldList AppendRange(FieldValues other)
            {
                int added = other.Count;
                var target = Writable(added);
                for (int i = 0; i < added; i++)
                    target._items[target._count++] = other[i];
                return target;
            }

            internal string Join(string separator)
            {
                return string.Join(separator, _items, 0, _count);
            }

            public IEnumerator<string> GetEnumerator()
            {
                for (int i = 0; i < _count; i++)
                    yield return _items[i];
            }

            IEnumerator IEnumerable.GetEnumerator()
            {
                return GetEnumerator();
            }

            private FieldList Writable(int extra)
            {
                int needed = _count + extra;
                if (_shared)
                {
                    var copy = new string[Math.Max(needed, _count * 2)];
                    Array.Copy(_items, copy, _count);
                    return new FieldList(copy, _count, shared: false);
                }

                if (needed > _items.Length)
                    Array.Resize(ref _items, Math.Max(needed, _items.Length * 2));
                return this;
            }
        }
    }
}
