using System;
using System.Text;

namespace TurboHTTP.Core.Internal
{
    /// <summary>
    /// The one definition of a form body whose message names no media type (#1872), shared by the modules that keep
    /// bodies: the HTTP Monitor (Observability), the JSON error-body copy (JSON) and recordings (Testing). RFC 9110
    /// section 8.3 lets a recipient examine such data; this examination only decides what to redact.
    /// </summary>
    /// <remarks>
    /// A body is an untyped form when all of this holds:
    /// <list type="bullet">
    /// <item><description>it is text: no control byte except tab, CR and LF;</description></item>
    /// <item><description>it starts like a form and not like JSON or markup: the first byte is none of
    /// <c>{ [ &lt;</c>, and the first name (up to the first <c>=</c> or <c>&amp;</c>) holds no
    /// whitespace;</description></item>
    /// <item><description>one of its <c>&amp;</c>-separated pairs has a <c>=</c> and a sensitive name, percent- and
    /// <c>+</c>-decoded, by the caller's predicate.</description></item>
    /// </list>
    /// It errs toward redaction: a serializer escapes spaces, line breaks and non-ASCII characters, but a form written
    /// by hand may not, so values and later names may hold them. A body without a sensitive name is not a form here,
    /// because there is nothing to redact in it. Callers look for JSON first.
    /// <para>The body may come in chunks, and how it is cut does not change the answer. The scan is linear and keeps
    /// at most <see cref="MaxNameBytes"/> bytes. A mutable struct for one reader; not thread-safe.</para>
    /// </remarks>
    internal struct UntypedFormProbe
    {
        /// <summary>
        /// Longest name that is matched, not counting the separators that <see cref="RedactionDefaults.NormalizeFieldName"/>
        /// ignores. A longer one is sensitive if it holds a percent-escape, which may shorten it, and otherwise not.
        /// </summary>
        internal const int MaxNameBytes = 1024;

        private static ReadOnlySpan<byte> Whitespace => new[] { (byte)' ', (byte)'\t', (byte)'\r', (byte)'\n' };

        private readonly Func<string, bool> _isSensitiveName;
        private byte[] _name;
        private int _nameLength;
        private bool _nameTooLong;
        private bool _nameHasEscape;
        private bool _started;
        private bool _pastFirstName;
        private bool _inValue;
        private bool _foundSensitiveName;
        private bool _ruledOut;

        /// <param name="isSensitiveName">
        /// Receives decoded names. Has to ignore the separators <see cref="RedactionDefaults.NormalizeFieldName"/> does.
        /// </param>
        internal UntypedFormProbe(Func<string, bool> isSensitiveName)
            : this()
        {
            _isSensitiveName = isSensitiveName ?? throw new ArgumentNullException(nameof(isSensitiveName));
        }

        /// <summary>Whether the bytes read so far are an untyped form. Later bytes may still change it.</summary>
        internal bool IsForm => _foundSensitiveName && !_ruledOut;

        /// <summary>Whether <paramref name="body"/>, a whole body or a captured prefix, is an untyped form.</summary>
        internal static bool Matches(ReadOnlySpan<byte> body, Func<string, bool> isSensitiveName)
        {
            var probe = new UntypedFormProbe(isSensitiveName);
            probe.Read(body, isLast: true);
            return probe.IsForm;
        }

        /// <summary>Reads the next chunk of the body.</summary>
        internal void Read(ReadOnlySpan<byte> bytes) => Read(bytes, isLast: false);

        private void Read(ReadOnlySpan<byte> bytes, bool isLast)
        {
            if (_ruledOut || bytes.IsEmpty)
                return;

            if ((!_started && (bytes[0] == '{' || bytes[0] == '[' || bytes[0] == '<')) || HasBinaryByte(bytes))
            {
                _ruledOut = true;
                return;
            }

            _started = true;
            while (!_foundSensitiveName && !bytes.IsEmpty)
            {
                if (_inValue)
                {
                    int next = bytes.IndexOf((byte)'&');
                    if (next < 0)
                        return;

                    _inValue = false;
                    bytes = bytes.Slice(next + 1);
                    continue;
                }

                int end = bytes.IndexOfAny((byte)'=', (byte)'&');
                var name = end < 0 ? bytes : bytes.Slice(0, end);
                if (!_pastFirstName && name.IndexOfAny(Whitespace) >= 0)
                {
                    _ruledOut = true;
                    return;
                }

                if (end < 0)
                {
                    if (!isLast)
                        KeepName(name);
                    return;
                }

                _pastFirstName = true;
                _inValue = bytes[end] == '=';
                _foundSensitiveName = _inValue && IsSensitiveName(name);
                _nameLength = 0;
                _nameTooLong = false;
                _nameHasEscape = false;
                bytes = bytes.Slice(end + 1);
            }
        }

        private static bool HasBinaryByte(ReadOnlySpan<byte> bytes)
        {
            for (int i = 0; i < bytes.Length; i++)
            {
                var b = bytes[i];
                if ((b < 0x20 && b != '\t' && b != '\r' && b != '\n') || b == 0x7F)
                    return true;
            }

            return false;
        }

        // Keeps a part of a name whose end is in a later chunk, or a long name, without the ignored separators.
        private void KeepName(ReadOnlySpan<byte> part)
        {
            for (int i = 0; i < part.Length; i++)
            {
                var b = part[i];
                if (b == '_' || b == '-' || b == '.' || b == '+' || b == ' ')
                    continue;

                _nameHasEscape |= b == '%';
                if (_nameLength == MaxNameBytes)
                {
                    _nameTooLong = true;
                    continue;
                }

                _name ??= new byte[MaxNameBytes];
                _name[_nameLength++] = b;
            }
        }

        private bool IsSensitiveName(ReadOnlySpan<byte> lastPart)
        {
            if (_nameLength > 0 || lastPart.Length > MaxNameBytes)
            {
                KeepName(lastPart);
                if (_nameTooLong)
                    return _nameHasEscape;

                lastPart = _name.AsSpan(0, _nameLength);
            }

            if (lastPart.IsEmpty)
                return false;

            try
            {
                return _isSensitiveName(
                    Uri.UnescapeDataString(Encoding.UTF8.GetString(lastPart).Replace('+', ' ')));
            }
            catch (UriFormatException)
            {
                // A runtime that rejects a malformed escape: the caller's redaction then fails closed.
                return true;
            }
        }
    }
}
