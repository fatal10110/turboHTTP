using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Files
{
    /// <summary>
    /// Fluent builder for multipart/form-data request bodies (file uploads).
    /// <para><b>Names and filenames:</b> both are sent as UTF-8 inside the quoted
    /// <c>name="..."</c> and <c>filename="..."</c> parameters (RFC 7578 sections 4.2 and 5.1.1).
    /// A double quote is percent-encoded as <c>%22</c> and a backslash is sent unchanged, as the
    /// WHATWG multipart/form-data encoding that browsers use does; no other character is escaped.
    /// No <c>filename*</c> parameter is sent: RFC 7578 section 4.2 says the RFC 5987/8187
    /// encoding MUST NOT be used in multipart/form-data. Control characters (U+0000 to U+001F,
    /// CR and LF included, and U+007F) are rejected in every name and filename, and a part
    /// content type must be an RFC 9110 media-type with no control characters.</para>
    /// <para><b>Boundary:</b> a boundary containing RFC 2046 bchars outside the RFC 9110 token
    /// set (<c>( ) , / : = ?</c>) is sent as a quoted-string in the <c>Content-Type</c>
    /// <c>boundary</c> parameter (RFC 2046 section 5.1.1, RFC 2045 section 5.1).</para>
    /// </summary>
    public class MultipartFormDataBuilder
    {
        private readonly List<IPart> _parts = new List<IPart>();
        private readonly string _boundary;

        // True when the caller chose the boundary. A random 128-bit GUID boundary cannot be
        // predicted by whoever supplies part payloads, so only a caller-supplied boundary is
        // checked against the payloads (RFC 2046 section 5.1.1) before the body is written.
        private readonly bool _boundaryIsCallerSupplied;

        /// <summary>
        /// Create a builder with a random boundary (<c>----TurboHTTP</c> followed by a new GUID).
        /// This is the constructor production code should use.
        /// </summary>
        public MultipartFormDataBuilder()
        {
            _boundary = "----TurboHTTP" + Guid.NewGuid().ToString("N");
        }

        /// <summary>
        /// Create a builder with a specific boundary. Intended for tests and reproducible output;
        /// production code should use the parameterless constructor, whose random boundary cannot
        /// be predicted by whoever supplies the part contents.
        /// Boundary must be 1-70 characters and contain only RFC 2046 bchars. A boundary with a
        /// character outside the RFC 9110 token set (<c>( ) , / : = ?</c>) is quoted by
        /// <see cref="GetContentType"/>.
        /// <para>Because a fixed boundary can be known in advance, <see cref="Build"/>,
        /// <see cref="WriteTo"/>, <see cref="BuildAsOwner"/> and <see cref="ApplyTo"/> throw
        /// <see cref="InvalidOperationException"/> when <c>--</c> followed by this boundary
        /// appears in a field value or file content at its start or right after a line feed,
        /// where a parser would read it as a delimiter line (RFC 2046 section 5.1.1).</para>
        /// </summary>
        /// <exception cref="ArgumentNullException">Boundary is null.</exception>
        /// <exception cref="ArgumentException">Boundary is empty, too long, or contains invalid characters.</exception>
        public MultipartFormDataBuilder(string boundary)
        {
            if (boundary == null) throw new ArgumentNullException(nameof(boundary));
            if (boundary.Length == 0 || boundary.Length > 70)
                throw new ArgumentException("Boundary must be 1-70 characters.", nameof(boundary));
            foreach (var c in boundary)
            {
                if (!IsValidBoundaryChar(c))
                    throw new ArgumentException(
                        $"Boundary contains invalid character '{c}'. Only alphanumeric, hyphens, and RFC 2046 bchars are allowed.",
                        nameof(boundary));
            }
            _boundary = boundary;
            _boundaryIsCallerSupplied = true;
        }

        /// <summary>
        /// The boundary string used to separate parts.
        /// </summary>
        public string Boundary => _boundary;

        /// <summary>
        /// Add a text field.
        /// </summary>
        /// <exception cref="ArgumentException">Name contains a control character (U+0000 to U+001F,
        /// including CR and LF, or U+007F).</exception>
        public MultipartFormDataBuilder AddField(string name, string value)
        {
            if (name == null) throw new ArgumentNullException(nameof(name));
            ValidateNoControlChars(name, nameof(name));
            _parts.Add(new TextPart(name, value ?? string.Empty));
            return this;
        }

        /// <summary>
        /// Add a file from a byte array.
        /// </summary>
        /// <param name="name">Form field name.</param>
        /// <param name="filename">File name sent in the <c>filename</c> parameter.</param>
        /// <param name="data">File content.</param>
        /// <param name="contentType">Part media type, for example <c>image/png</c> or
        /// <c>text/plain; charset=utf-8</c>. <c>null</c> means <c>application/octet-stream</c>.</param>
        /// <exception cref="ArgumentException">Name or filename contains a control character
        /// (U+0000 to U+001F, including CR and LF, or U+007F), or
        /// <paramref name="contentType"/> is not an RFC 9110 media-type (for example it contains CR,
        /// LF or another control character).</exception>
        public MultipartFormDataBuilder AddFile(
            string name, string filename, byte[] data,
            string contentType = ContentTypes.OctetStream)
        {
            if (name == null) throw new ArgumentNullException(nameof(name));
            if (filename == null) throw new ArgumentNullException(nameof(filename));
            if (data == null) throw new ArgumentNullException(nameof(data));
            ValidateNoControlChars(name, nameof(name));
            ValidateNoControlChars(filename, nameof(filename));
            contentType ??= ContentTypes.OctetStream;
            ValidateMediaType(contentType, nameof(contentType));
            _parts.Add(new FilePart(name, filename, data, contentType));
            return this;
        }

        /// <summary>
        /// Add a file read from disk.
        /// <para><b>Memory Note:</b> Reads the entire file into memory via File.ReadAllBytes().
        /// For very large files on mobile, consider using AddFile() with a pre-loaded byte array
        /// and monitoring available memory.</para>
        /// </summary>
        /// <param name="name">Form field name.</param>
        /// <param name="filePath">Path of the file to read; its file name is sent as <c>filename</c>.</param>
        /// <param name="contentType">Part media type, for example <c>image/png</c>.
        /// <c>null</c> means <c>application/octet-stream</c>.</param>
        /// <exception cref="ArgumentException">Name or file name contains a control character
        /// (U+0000 to U+001F, including CR and LF, or U+007F), or
        /// <paramref name="contentType"/> is not an RFC 9110 media-type (for example it contains CR,
        /// LF or another control character).</exception>
        public MultipartFormDataBuilder AddFileFromDisk(
            string name, string filePath,
            string contentType = ContentTypes.OctetStream)
        {
            if (name == null) throw new ArgumentNullException(nameof(name));
            if (filePath == null) throw new ArgumentNullException(nameof(filePath));
            // Validate before reading the file so a bad content type costs no I/O.
            if (contentType != null) ValidateMediaType(contentType, nameof(contentType));
            var data = File.ReadAllBytes(filePath);
            var filename = Path.GetFileName(filePath);
            return AddFile(name, filename, data, contentType);
        }

        /// <summary>
        /// Build the multipart/form-data body as a byte array.
        /// </summary>
        /// <exception cref="InvalidOperationException">The boundary was supplied by the caller and
        /// occurs as a delimiter in a part's content.</exception>
        public byte[] Build()
        {
            EnsureBoundaryNotInPayloads();
            using (var stream = new MemoryStream())
            {
                foreach (var part in _parts)
                {
                    WriteBytes(stream, $"--{_boundary}\r\n");
                    part.WriteTo(stream);
                }

                WriteBytes(stream, $"--{_boundary}--\r\n");
                return stream.ToArray();
            }
        }

        /// <summary>
        /// Write the multipart/form-data body directly into <paramref name="output"/>
        /// without allocating an intermediate byte array.
        /// </summary>
        /// <exception cref="InvalidOperationException">The boundary was supplied by the caller and
        /// occurs as a delimiter in a part's content. Nothing is written to
        /// <paramref name="output"/> in that case.</exception>
        public void WriteTo(IBufferWriter<byte> output)
        {
            if (output == null) throw new ArgumentNullException(nameof(output));
            EnsureBoundaryNotInPayloads();

            // Wrap the IBufferWriter<byte> in a thin stream adapter so IPart.WriteTo(Stream)
            // can write to it without changes to the IPart interface.
            using var adapter = new BufferWriterStream(output);
            foreach (var part in _parts)
            {
                WriteBytes(adapter, $"--{_boundary}\r\n");
                part.WriteTo(adapter);
            }
            WriteBytes(adapter, $"--{_boundary}--\r\n");
        }

        /// <summary>
        /// Build the multipart/form-data body as a pool-owned buffer.
        /// The caller is responsible for disposing the returned owner.
        /// </summary>
        /// <exception cref="InvalidOperationException">The boundary was supplied by the caller and
        /// occurs as a delimiter in a part's content.</exception>
        public IMemoryOwner<byte> BuildAsOwner()
        {
            var writer = new PooledArrayBufferWriter();
            try
            {
                WriteTo(writer);
                return writer.DetachAsOwner();
            }
            catch
            {
                writer.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Get the Content-Type header value including boundary parameter.
        /// <para>The boundary is sent as a token when every character is an RFC 9110 tchar (the
        /// random default boundary always is) and as a quoted-string otherwise, for example
        /// <c>multipart/form-data; boundary="a=b:c/d"</c> (RFC 2046 section 5.1.1).</para>
        /// </summary>
        public string GetContentType()
        {
            // A token boundary stays unquoted for older proxies and servers. RFC 2046 bchars outside
            // the token set ( ) , / : = ? are tspecials, so such a boundary must be a quoted-string
            // (RFC 2046 section 5.1.1, RFC 2045 section 5.1). bchars contain neither '"' nor '\',
            // so the quoted form needs no quoted-pair.
            return IsToken(_boundary)
                ? $"multipart/form-data; boundary={_boundary}"
                : $"multipart/form-data; boundary=\"{_boundary}\"";
        }

        /// <summary>
        /// Apply this multipart data to a request (sets body + Content-Type).
        /// Uses a pooled buffer to avoid intermediate byte[] allocations.
        /// <para>Prefer the fluent
        /// <see cref="FileRequestBuilderExtensions.WithMultipartBody"/>, which does the same and
        /// returns the request.</para>
        /// </summary>
        /// <exception cref="InvalidOperationException">The boundary was supplied by the caller and
        /// occurs as a delimiter in a part's content; the request is left unchanged.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="request"/> is null.</exception>
        /// <exception cref="ObjectDisposedException"><paramref name="request"/> is disposed; no body is built.</exception>
        public void ApplyTo(UHttpRequest request)
        {
            ApplyToRequest(request);
        }

        // The one implementation of ApplyTo and WithMultipartBody.
        internal UHttpRequest ApplyToRequest(UHttpRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            // Rejected before the body is built, so a disposed request costs no pooled buffer (#1035).
            request.ThrowIfDisposed();
            var owner = BuildAsOwner();
            try
            {
                request.WithLeasedBody(owner, owner.Memory.Length);
            }
            catch (ObjectDisposedException)
            {
                // Disposed concurrently: WithLeasedBody threw before storing the body, so return it to
                // the pool. Any other failure comes after the request stored (and owns) the body.
                owner.Dispose();
                throw;
            }

            // The request owns the body from here and disposes it; a failure below must not dispose it again.
            request.WithHeader("Content-Type", GetContentType());
            return request;
        }

        /// <summary>
        /// Encode a name or filename for the inside of a quoted Content-Disposition parameter the
        /// way the WHATWG multipart/form-data encoding (what browsers send, RFC 7578 section 4.2)
        /// does: <c>"</c> becomes <c>%22</c> and a backslash is sent unchanged, because many
        /// server parsers do not unescape a quoted-pair. CR and LF, which WHATWG encodes as
        /// <c>%0D</c> and <c>%0A</c>, never get here: <see cref="ValidateNoControlChars"/>
        /// rejects them.
        /// </summary>
        private static string EncodeQuotedParameterValue(string value)
        {
            return value.IndexOf('"') < 0 ? value : value.Replace("\"", "%22");
        }

        /// <summary>
        /// Reject control characters (U+0000 to U+001F, CR and LF included, and U+007F) in a name or
        /// filename: CR and LF would end the part header line, and NUL or another control character
        /// can truncate or alter the value in server parsers.
        /// </summary>
        private static void ValidateNoControlChars(string value, string paramName)
        {
            foreach (var c in value)
            {
                if (c < ' ' || c == '\u007F')
                    throw new ArgumentException(
                        "Value must not contain control characters (U+0000 to U+001F or U+007F).", paramName);
            }
        }

        private static bool IsToken(string s)
        {
            if (s.Length == 0) return false;
            foreach (var c in s)
            {
                if (!IsTChar(c)) return false;
            }

            return true;
        }

        /// <summary>
        /// Validate <paramref name="value"/> as an RFC 9110 section 8.3.1 media-type:
        /// <c>type "/" subtype *( OWS ";" OWS [ token "=" ( token / quoted-string ) ] )</c>.
        /// Stricter than the grammar for a sender: OWS is spaces only, and every control character
        /// (HTAB included), DEL and non-ASCII character is rejected, so the value cannot end the
        /// part's <c>Content-Type</c> header line or inject another header or part.
        /// </summary>
        private static void ValidateMediaType(string value, string paramName)
        {
            if (!IsValidMediaType(value))
                throw new ArgumentException(
                    "Content type must be an RFC 9110 media-type (type/subtype with optional parameters) " +
                    "without control or non-ASCII characters.", paramName);
        }

        private static bool IsValidMediaType(string s)
        {
            var i = 0;
            if (!SkipToken(s, ref i)) return false;
            if (i >= s.Length || s[i] != '/') return false;
            i++;
            if (!SkipToken(s, ref i)) return false;

            while (i < s.Length)
            {
                SkipSpaces(s, ref i);
                if (i >= s.Length || s[i] != ';') return false;
                i++;
                SkipSpaces(s, ref i);
                // Empty parameters (";;" or a trailing ";") are allowed by the grammar.
                if (i >= s.Length || s[i] == ';') continue;

                if (!SkipToken(s, ref i)) return false;
                if (i >= s.Length || s[i] != '=') return false;
                i++;
                if (i < s.Length && s[i] == '"')
                {
                    if (!SkipQuotedString(s, ref i)) return false;
                }
                else if (!SkipToken(s, ref i))
                {
                    return false;
                }
            }

            return true;
        }

        private static void SkipSpaces(string s, ref int i)
        {
            while (i < s.Length && s[i] == ' ') i++;
        }

        // token = 1*tchar
        private static bool SkipToken(string s, ref int i)
        {
            var start = i;
            while (i < s.Length && IsTChar(s[i])) i++;
            return i > start;
        }

        // quoted-string = DQUOTE *( qdtext / quoted-pair ) DQUOTE, restricted to printable ASCII
        // plus SP (no HTAB, no obs-text).
        private static bool SkipQuotedString(string s, ref int i)
        {
            i++; // opening DQUOTE
            while (i < s.Length)
            {
                var c = s[i];
                if (c == '"')
                {
                    i++;
                    return true;
                }

                if (c == '\\')
                {
                    i++;
                    if (i >= s.Length || s[i] < 0x20 || s[i] > 0x7E) return false;
                }
                else if (c < 0x20 || c > 0x7E)
                {
                    return false;
                }

                i++;
            }

            return false; // unterminated
        }

        // RFC 9110 section 5.6.2 tchar.
        private static bool IsTChar(char c)
        {
            if (c >= 'A' && c <= 'Z') return true;
            if (c >= 'a' && c <= 'z') return true;
            if (c >= '0' && c <= '9') return true;
            switch (c)
            {
                case '!':
                case '#':
                case '$':
                case '%':
                case '&':
                case '\'':
                case '*':
                case '+':
                case '-':
                case '.':
                case '^':
                case '_':
                case '`':
                case '|':
                case '~':
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// RFC 2046 section 5.1.1: the delimiter line (CRLF "--" boundary) must not occur inside an
        /// encapsulated part. With a caller-supplied boundary, throw before anything is written
        /// when a payload holds "--" + boundary at its start (it follows the part's blank header
        /// line, so it is CRLF "--" boundary on the wire) or right after a LF (CRLF, and the bare
        /// LF some lenient parsers also accept as a line break).
        /// </summary>
        private void EnsureBoundaryNotInPayloads()
        {
            if (!_boundaryIsCallerSupplied) return;

            var dashBoundary = "--" + _boundary;
            byte[] dashBoundaryBytes = null;
            for (var p = 0; p < _parts.Count; p++)
            {
                bool found;
                switch (_parts[p])
                {
                    case TextPart text:
                        // The boundary is ASCII and UTF-8 maps ASCII one to one (every byte of a
                        // non-ASCII character is >= 0x80), so a char search equals a byte search.
                        found = ContainsDelimiter(text.Value, dashBoundary);
                        break;
                    case FilePart file:
                        dashBoundaryBytes ??= Encoding.ASCII.GetBytes(dashBoundary);
                        found = ContainsDelimiter(file.Data, dashBoundaryBytes);
                        break;
                    default:
                        found = false;
                        break;
                }

                if (found)
                    throw new InvalidOperationException(
                        "The multipart boundary occurs as a delimiter in the content of part " + p +
                        " (RFC 2046 section 5.1.1). Use the parameterless constructor for a random boundary, " +
                        "or choose a boundary that does not occur in the content.");
            }
        }

        private static bool ContainsDelimiter(string payload, string dashBoundary)
        {
            var from = 0;
            while (from < payload.Length)
            {
                var idx = payload.IndexOf(dashBoundary, from, StringComparison.Ordinal);
                if (idx < 0) return false;
                if (idx == 0 || payload[idx - 1] == '\n') return true;
                from = idx + 1;
            }

            return false;
        }

        private static bool ContainsDelimiter(byte[] payload, byte[] dashBoundary)
        {
            var span = new ReadOnlySpan<byte>(payload);
            var needle = new ReadOnlySpan<byte>(dashBoundary);
            var offset = 0;
            while (offset < span.Length)
            {
                var idx = span.Slice(offset).IndexOf(needle);
                if (idx < 0) return false;
                var abs = offset + idx;
                if (abs == 0 || span[abs - 1] == (byte)'\n') return true;
                offset = abs + 1;
            }

            return false;
        }

        /// <summary>
        /// RFC 2046 bchars: DIGIT / ALPHA / ' ( ) + _ , - . / : = ?
        /// Intentionally excludes space for stricter interoperability and simpler parsing.
        /// </summary>
        private static bool IsValidBoundaryChar(char c)
        {
            if (c >= 'A' && c <= 'Z') return true;
            if (c >= 'a' && c <= 'z') return true;
            if (c >= '0' && c <= '9') return true;
            return c == '\'' || c == '(' || c == ')' || c == '+' || c == '_' ||
                   c == ',' || c == '-' || c == '.' || c == '/' || c == ':' ||
                   c == '=' || c == '?';
        }

        // WriteBytes and IPart.WriteTo accept Stream instead of MemoryStream so that
        // Phase 19a.2 can substitute an IBufferWriter<byte>-backed stream without
        // changing the IPart implementations. Public behavior is byte-identical.
        private static void WriteBytes(Stream stream, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            stream.Write(bytes, 0, bytes.Length);
        }

        private interface IPart
        {
            void WriteTo(Stream stream);
        }

        private sealed class TextPart : IPart
        {
            private readonly string _name;
            private readonly string _value;

            public TextPart(string name, string value)
            {
                _name = name;
                _value = value;
            }

            public string Value => _value;

            public void WriteTo(Stream stream)
            {
                var header = Encoding.UTF8.GetBytes(
                    $"Content-Disposition: form-data; name=\"{EncodeQuotedParameterValue(_name)}\"\r\n\r\n");
                stream.Write(header, 0, header.Length);

                var value = Encoding.UTF8.GetBytes(_value + "\r\n");
                stream.Write(value, 0, value.Length);
            }
        }

        private sealed class FilePart : IPart
        {
            private readonly string _name;
            private readonly string _filename;
            private readonly byte[] _data;
            private readonly string _contentType;

            public FilePart(string name, string filename, byte[] data, string contentType)
            {
                _name = name;
                _filename = filename;
                _data = data;
                _contentType = contentType;
            }

            public byte[] Data => _data;

            public void WriteTo(Stream stream)
            {
                var header = Encoding.UTF8.GetBytes(
                    $"Content-Disposition: form-data; name=\"{EncodeQuotedParameterValue(_name)}\"; filename=\"{EncodeQuotedParameterValue(_filename)}\"\r\n" +
                    $"Content-Type: {_contentType}\r\n\r\n");
                stream.Write(header, 0, header.Length);
                stream.Write(_data, 0, _data.Length);

                var crlf = Encoding.UTF8.GetBytes("\r\n");
                stream.Write(crlf, 0, crlf.Length);
            }
        }

        /// <summary>
        /// Minimal write-only <see cref="Stream"/> adapter over <see cref="IBufferWriter{byte}"/>.
        /// Allows IPart.WriteTo(Stream) implementations to target an IBufferWriter without changes.
        /// Only Write(byte[], int, int) is supported; all read/seek operations throw.
        /// </summary>
        private sealed class BufferWriterStream : Stream
        {
            private readonly IBufferWriter<byte> _writer;
            private bool _disposed;

            public BufferWriterStream(IBufferWriter<byte> writer)
            {
                _writer = writer ?? throw new ArgumentNullException(nameof(writer));
            }

            public override bool CanWrite => !_disposed;
            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(BufferWriterStream));
                if (count <= 0) return;
                var span = _writer.GetSpan(count);
                buffer.AsSpan(offset, count).CopyTo(span);
                _writer.Advance(count);
            }

            public override void Flush() { }

            public override int Read(byte[] buffer, int offset, int count) =>
                throw new NotSupportedException("BufferWriterStream is write-only.");

            public override long Seek(long offset, SeekOrigin origin) =>
                throw new NotSupportedException("BufferWriterStream does not support seeking.");

            public override void SetLength(long value) =>
                throw new NotSupportedException("BufferWriterStream does not support SetLength.");

            protected override void Dispose(bool disposing)
            {
                _disposed = true;
                base.Dispose(disposing);
            }
        }
    }
}
