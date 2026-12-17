#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections;
using System.Collections.Generic;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Core
{
    /// <summary>
    /// Case-insensitive HTTP header collection with multi-value support.
    /// Per RFC 9110 Section 5.3, multiple header field lines with the same name
    /// can be combined with comma separation, except for Set-Cookie (RFC 6265).
    /// </summary>
    public class HttpHeaders : IEnumerable<KeyValuePair<string, string>>
    {
        /// <summary>
        /// A frozen, empty instance of <see cref="HttpHeaders"/>.
        /// </summary>
        public static readonly HttpHeaders Empty = new HttpHeaders(true);

        private readonly Dictionary<string, List<string>> _headers;
        private readonly bool _frozen;
        private readonly bool _requestFields;

        /// <summary>Creates empty headers with case-insensitive names.</summary>
        public HttpHeaders() : this(false)
        {
        }

        internal HttpHeaders(bool frozen)
            : this(frozen, requestFields: false)
        {
        }

        private HttpHeaders(bool frozen, bool requestFields)
        {
            _headers = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            _frozen = frozen;
            _requestFields = requestFields;
        }

        /// <summary>
        /// True for the collection a <see cref="UHttpRequest"/> owns (#573): <see cref="Set"/>,
        /// <see cref="Add"/> and the indexer throw <see cref="ArgumentException"/> at the call site
        /// for a field that may not be sent (<see cref="HttpFieldSyntax.ValidateRequestField"/>).
        /// Other collections (response headers, trailers, caller-built sets) keep the lenient
        /// blank-name check; what they hold is validated when it is copied into a request.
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
            var headers = CreateRequestFields();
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
            if (source == null)
                return;

            foreach (var kvp in source._headers)
            {
                if (kvp.Value.Count > 0)
                    _headers[kvp.Key] = new List<string>(kvp.Value);
            }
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
                if (kvp.Value.Count == 0)
                    continue;

                if (_headers.TryGetValue(kvp.Key, out var values))
                    values.AddRange(kvp.Value);
                else
                    _headers[kvp.Key] = new List<string>(kvp.Value);
            }
        }

        /// <summary>
        /// Test seam: adds a field with no validation at all, so transport tests can prove the
        /// transport's last-line check still rejects a field that reached it. No production caller.
        /// </summary>
        internal void AddUnvalidatedForTesting(string name, string value)
        {
            ThrowIfFrozen();
            if (_headers.TryGetValue(name, out var values))
                values.Add(value ?? string.Empty);
            else
                _headers[name] = new List<string> { value ?? string.Empty };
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

            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("Header name cannot be null or empty", nameof(name));
        }

        /// <summary>
        /// Set a header, replacing all existing values for that name.
        /// </summary>
        /// <exception cref="ArgumentException">The name is null or blank; for the headers of a
        /// <see cref="UHttpRequest"/>, also a name that is not an RFC 9110 token or a value that is not a
        /// valid field value (control characters other than HTAB, DEL, characters above U+00FF, or
        /// leading/trailing whitespace).</exception>
        public void Set(string name, string value)
        {
            ThrowIfFrozen();
            ValidateField(name, value);

            _headers[name] = new List<string> { value ?? string.Empty };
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

            if (_headers.TryGetValue(name, out var values))
            {
                values.Add(value ?? string.Empty);
            }
            else
            {
                _headers[name] = new List<string> { value ?? string.Empty };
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
            if (_headers.TryGetValue(name, out var values) && values.Count > 0)
                return values[0];
            return null;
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

            if (!_headers.TryGetValue(name, out var values) || values.Count == 0)
                return null;
            if (values.Count == 1)
                return values[0];
            return string.Join(", ", values);
        }

        /// <summary>
        /// Get all values for a header name.
        /// Returns empty list if the header is not present.
        /// </summary>
        public IReadOnlyList<string> GetValues(string name)
        {
            if (_headers.TryGetValue(name, out var values))
                return values;
            return Array.Empty<string>();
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
            return _headers.Remove(name);
        }

        /// <summary>
        /// Get all header names.
        /// </summary>
        public IEnumerable<string> Names => _headers.Keys;

        /// <summary>
        /// Remove all headers.
        /// </summary>
        public void Clear()
        {
            ThrowIfFrozen();
            _headers.Clear();
        }

        /// <summary>
        /// Get the number of distinct header names.
        /// </summary>
        public int Count => _headers.Count;

        /// <summary>
        /// Create a deep copy of this header collection.
        /// </summary>
        public HttpHeaders Clone()
        {
            var clone = new HttpHeaders();
            foreach (var kvp in _headers)
            {
                clone._headers[kvp.Key] = new List<string>(kvp.Value);
            }
            return clone;
        }

        /// <summary>
        /// Enumerates headers as key-value pairs.
        /// Multi-value headers yield one item per value in insertion order.
        /// </summary>
        public IEnumerator<KeyValuePair<string, string>> GetEnumerator()
        {
            foreach (var kvp in _headers)
            {
                for (int i = 0; i < kvp.Value.Count; i++)
                    yield return new KeyValuePair<string, string>(kvp.Key, kvp.Value[i]);
            }
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }

        /// <summary>
        /// Indexer for convenient access: headers["Content-Type"]
        /// Gets the first value; sets replaces all values.
        /// </summary>
        public string this[string name]
        {
            get => Get(name);
            set => Set(name, value);
        }

        private void ThrowIfFrozen()
        {
            if (_frozen)
            {
                throw new InvalidOperationException(
                    "Cannot modify a frozen HttpHeaders instance.");
            }
        }
    }
}
