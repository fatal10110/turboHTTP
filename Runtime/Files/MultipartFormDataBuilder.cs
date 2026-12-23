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
    /// <para><b>Size:</b> the builder has no size limit of its own; only what holds the body limits it.
    /// <see cref="ApplyTo"/> streams a large body, so it sends every body the other methods can build
    /// and larger ones. <see cref="Build"/> and <see cref="BuildAsOwner"/> return one array and
    /// throw <see cref="InvalidOperationException"/> above 2,147,483,591 bytes (the largest byte array),
    /// before any memory is allocated for the body. <see cref="WriteTo"/> is limited by the writer it is given.</para>
    /// <para><b>Files from disk:</b> <see cref="AddFileFromDisk"/> only remembers the path. The file length
    /// is read when the body is built or applied and the content when it is written or sent, so the file must
    /// exist, unchanged, until then. A file whose size changed in between fails with an
    /// <see cref="IOException"/>, never with a wrong length.</para>
    /// </summary>
    public class MultipartFormDataBuilder
    {
        // The largest byte array .NET allocates (Array.MaxLength, not in .NET Standard 2.1).
        private const int MaxArrayLength = 0x7FFFFFC7;

        // Up to this size a body without files is copied into a pooled buffer. ArrayPool.Shared keeps no
        // larger array, so a larger copy would be a fresh large-object allocation; it is streamed instead.
        private const int MaxPooledBodyLength = 1024 * 1024;

        private const int WriteChunkSize = 65536;

        private readonly List<Part> _parts = new List<Part>();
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
            _parts.Add(new Part(
                $"Content-Disposition: form-data; name=\"{EncodeQuotedParameterValue(name)}\"\r\n\r\n",
                text: value ?? string.Empty));
            return this;
        }

        /// <summary>
        /// Add a file from a byte array.
        /// </summary>
        /// <param name="name">Form field name.</param>
        /// <param name="filename">File name sent in the <c>filename</c> parameter.</param>
        /// <param name="data">File content. The array is not copied: do not change it until the body is
        /// built, or until the request it is applied to has completed.</param>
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
            _parts.Add(new Part(BuildFileHeader(name, filename, contentType), data: data));
            return this;
        }

        private static string BuildFileHeader(string name, string filename, string contentType)
        {
            ValidateNoControlChars(name, nameof(name));
            ValidateNoControlChars(filename, nameof(filename));
            contentType ??= ContentTypes.OctetStream;
            ValidateMediaType(contentType, nameof(contentType));
            return $"Content-Disposition: form-data; name=\"{EncodeQuotedParameterValue(name)}\"; filename=\"{EncodeQuotedParameterValue(filename)}\"\r\n" +
                   $"Content-Type: {contentType}\r\n\r\n";
        }

        /// <summary>
        /// Add a file from disk by its path. The content is not read here: <see cref="ApplyTo"/> streams it
        /// from the file each time the request is sent (retries and redirects open the file again), and
        /// <see cref="Build"/>, <see cref="WriteTo"/> and <see cref="BuildAsOwner"/> read it when called. The
        /// file must stay in place and unchanged until then; if its size changes after the body length was
        /// computed, reading or sending the body fails.
        /// </summary>
        /// <param name="name">Form field name.</param>
        /// <param name="filePath">Path of the file to read; its file name is sent as <c>filename</c>.</param>
        /// <param name="contentType">Part media type, for example <c>image/png</c>.
        /// <c>null</c> means <c>application/octet-stream</c>.</param>
        /// <exception cref="ArgumentException">Name or file name contains a control character
        /// (U+0000 to U+001F, including CR and LF, or U+007F), or
        /// <paramref name="contentType"/> is not an RFC 9110 media-type (for example it contains CR,
        /// LF or another control character).</exception>
        /// <exception cref="FileNotFoundException">The file does not exist.</exception>
        public MultipartFormDataBuilder AddFileFromDisk(
            string name, string filePath,
            string contentType = ContentTypes.OctetStream)
        {
            if (name == null) throw new ArgumentNullException(nameof(name));
            if (filePath == null) throw new ArgumentNullException(nameof(filePath));
            var header = BuildFileHeader(name, Path.GetFileName(filePath), contentType);

            // The full path, so a later change of the current directory does not select another file.
            var file = new FileInfo(filePath);
            if (!file.Exists)
                throw new FileNotFoundException("The file to upload does not exist.", filePath);

            _parts.Add(new Part(header, filePath: file.FullName));
            return this;
        }

        /// <summary>
        /// Build the multipart/form-data body as a byte array.
        /// </summary>
        /// <exception cref="InvalidOperationException">The boundary was supplied by the caller and
        /// occurs as a delimiter in a part's content, or the body is larger than 2,147,483,591 bytes.</exception>
        /// <exception cref="IOException">A file from disk cannot be read, or changed size while it was read.</exception>
        public byte[] Build()
        {
            var content = CreateContent();
            var body = new byte[GetArrayLength(content)];
            Fill(content, body);
            return body;
        }

        /// <summary>
        /// Write the multipart/form-data body directly into <paramref name="output"/>
        /// without allocating an intermediate byte array.
        /// </summary>
        /// <exception cref="InvalidOperationException">The boundary was supplied by the caller and
        /// occurs as a delimiter in a part's content. Nothing is written to
        /// <paramref name="output"/> in that case.</exception>
        /// <exception cref="IOException">A file from disk cannot be read, or changed size while it was read;
        /// the parts before it may have been written to <paramref name="output"/>.</exception>
        public void WriteTo(IBufferWriter<byte> output)
        {
            if (output == null) throw new ArgumentNullException(nameof(output));
            var content = CreateContent();

            using var source = content.OpenRead(asynchronous: false);
            var remaining = content.Length;
            while (remaining > 0)
            {
                var read = source.Read(output.GetSpan((int)Math.Min(remaining, WriteChunkSize)));
                output.Advance(read);
                remaining -= read;
            }
        }

        /// <summary>
        /// Build the multipart/form-data body as a pool-owned buffer.
        /// The caller is responsible for disposing the returned owner.
        /// </summary>
        /// <exception cref="InvalidOperationException">The boundary was supplied by the caller and
        /// occurs as a delimiter in a part's content, or the body is larger than 2,147,483,591 bytes.</exception>
        /// <exception cref="IOException">A file from disk cannot be read, or changed size while it was read.</exception>
        public IMemoryOwner<byte> BuildAsOwner()
        {
            return BuildAsOwner(CreateContent());
        }

        private static IMemoryOwner<byte> BuildAsOwner(MultipartContent content)
        {
            var owner = ArrayPoolMemoryOwner<byte>.Rent(GetArrayLength(content));
            try
            {
                Fill(content, owner.Memory.Span);
                return owner;
            }
            catch
            {
                owner.Dispose();
                throw;
            }
        }

        private static int GetArrayLength(MultipartContent content)
        {
            if (content.Length > MaxArrayLength)
                throw new InvalidOperationException(
                    $"The multipart body has {content.Length} bytes and does not fit in one array " +
                    $"(at most {MaxArrayLength} bytes). Use ApplyTo or WithMultipartBody, which stream it.");

            return (int)content.Length;
        }

        // The destination has exactly the length of the content, and the source fails rather than end early.
        private static void Fill(MultipartContent content, Span<byte> destination)
        {
            using var source = content.OpenRead(asynchronous: false);
            while (!destination.IsEmpty)
                destination = destination.Slice(source.Read(destination));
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
        /// <para>A body with a file from disk, or larger than 1 MiB, is streamed part by part with a known
        /// <c>Content-Length</c>: memory use does not grow with the size of the files, and each send opens
        /// them again. The request then has no buffered content (<c>TryGetBufferedContent</c> returns
        /// <c>false</c>). Any other body is copied into a pooled buffer that the request owns.</para>
        /// <para>With a caller-supplied boundary, files from disk are read once here to check
        /// their content for the boundary.</para>
        /// <para>Prefer the fluent
        /// <see cref="FileRequestBuilderExtensions.WithMultipartBody"/>, which does the same and
        /// returns the request.</para>
        /// </summary>
        /// <exception cref="InvalidOperationException">The boundary was supplied by the caller and
        /// occurs as a delimiter in a part's content; the request is left unchanged.</exception>
        /// <exception cref="IOException">A file from disk no longer exists; the request is left unchanged.</exception>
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
            var content = CreateContent();
            if (content.HasFiles || content.Length > MaxPooledBodyLength)
                request.WithContentInternal(new MultipartRequestBody(content));
            else
                ApplyPooled(request, content);

            request.WithHeader("Content-Type", GetContentType());
            return request;
        }

        private static void ApplyPooled(UHttpRequest request, MultipartContent content)
        {
            var owner = BuildAsOwner(content);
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
                if (!HttpFieldSyntax.IsTokenChar(c)) return false;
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
            while (i < s.Length && HttpFieldSyntax.IsTokenChar(s[i])) i++;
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

        /// <summary>
        /// Takes a snapshot of the parts and reads the current length of every file, which fixes the body
        /// length.
        /// <para>RFC 2046 section 5.1.1: the delimiter line (CRLF "--" boundary) must not occur inside an
        /// encapsulated part. With a caller-supplied boundary, throw before anything is written
        /// when a payload holds "--" + boundary at its start (it follows the part's blank header
        /// line, so it is CRLF "--" boundary on the wire) or right after a LF (CRLF, and the bare
        /// LF some lenient parsers also accept as a line break).</para>
        /// </summary>
        private MultipartContent CreateContent()
        {
            var dashBoundary = "--" + _boundary;
            var delimiter = _boundaryIsCallerSupplied ? Encoding.ASCII.GetBytes(dashBoundary) : null;
            var crlf = MultipartSegment.FromBytes(new[] { (byte)'\r', (byte)'\n' });
            var segments = new List<MultipartSegment>(_parts.Count * 3 + 1);
            for (var p = 0; p < _parts.Count; p++)
            {
                var part = _parts[p];
                if (delimiter != null && ContainsDelimiter(part, dashBoundary, delimiter))
                    throw new InvalidOperationException(
                        "The multipart boundary occurs as a delimiter in the content of part " + p +
                        " (RFC 2046 section 5.1.1). Use the parameterless constructor for a random boundary, " +
                        "or choose a boundary that does not occur in the content.");

                var head = dashBoundary + "\r\n" + part.Header;
                if (part.Text != null)
                {
                    segments.Add(MultipartSegment.FromBytes(Encoding.UTF8.GetBytes(head + part.Text + "\r\n")));
                    continue;
                }

                segments.Add(MultipartSegment.FromBytes(Encoding.UTF8.GetBytes(head)));
                if (part.FilePath != null)
                    segments.Add(MultipartSegment.FromFile(part.FilePath));
                else if (part.Data.Length > 0)
                    segments.Add(MultipartSegment.FromBytes(part.Data));
                segments.Add(crlf);
            }

            segments.Add(MultipartSegment.FromBytes(Encoding.UTF8.GetBytes(dashBoundary + "--\r\n")));
            return new MultipartContent(segments, delimiter);
        }

        private static bool ContainsDelimiter(Part part, string dashBoundary, byte[] delimiter)
        {
            // The boundary is ASCII and UTF-8 maps ASCII one to one (every byte of a non-ASCII
            // character is >= 0x80), so a char search equals a byte search.
            if (part.Text != null)
                return ContainsDelimiter(part.Text, dashBoundary);

            var scanner = new MultipartDelimiterScanner(delimiter);
            if (part.Data != null)
                return scanner.Feed(part.Data);

            using var file = new FileStream(
                part.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
            var buffer = ByteArrayPool.Rent(WriteChunkSize);
            try
            {
                int read;
                while ((read = file.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (scanner.Feed(new ReadOnlySpan<byte>(buffer, 0, read)))
                        return true;
                }

                return false;
            }
            finally
            {
                ByteArrayPool.Return(buffer);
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

        // One part: its header block and exactly one of text, data and file path.
        private sealed class Part
        {
            public Part(string header, string text = null, byte[] data = null, string filePath = null)
            {
                Header = header;
                Text = text;
                Data = data;
                FilePath = filePath;
            }

            public string Header { get; }

            public string Text { get; }

            public byte[] Data { get; }

            public string FilePath { get; }
        }
    }
}
