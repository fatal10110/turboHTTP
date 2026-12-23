using System;
using System.Collections.Generic;
using System.IO;

namespace TurboHTTP.Files
{
    /// <summary>
    /// An immutable snapshot of a <see cref="MultipartFormDataBuilder"/>: the byte segments of the body
    /// in wire order and their exact total length. Every output of the builder reads these segments, so
    /// all of them carry the same bytes.
    /// </summary>
    internal sealed class MultipartContent
    {
        private readonly byte[] _delimiter;

        /// <param name="segments">The body in wire order.</param>
        /// <param name="delimiter"><c>"--" + boundary</c> when the caller chose the boundary, so the file
        /// contents are checked for it while they are read; otherwise <c>null</c>.</param>
        internal MultipartContent(List<MultipartSegment> segments, byte[] delimiter)
        {
            Segments = segments.ToArray();
            _delimiter = delimiter;
            foreach (var segment in Segments)
            {
                Length += segment.Length;
                HasFiles |= segment.FilePath != null;
            }
        }

        internal MultipartSegment[] Segments { get; }

        internal long Length { get; }

        internal bool HasFiles { get; }

        /// <summary>Opens a reader over the whole body. <paramref name="asynchronous"/> selects how the files are opened.</summary>
        internal MultipartReadStream OpenRead(bool asynchronous)
        {
            return new MultipartReadStream(Segments, _delimiter, asynchronous);
        }
    }

    /// <summary>A run of body bytes: held in memory, or the whole content of a file.</summary>
    internal readonly struct MultipartSegment
    {
        private MultipartSegment(byte[] data, string filePath, long length)
        {
            Data = data;
            FilePath = filePath;
            Length = length;
        }

        /// <summary>The bytes, or <c>null</c> for a file.</summary>
        internal byte[] Data { get; }

        /// <summary>The file to read, or <c>null</c> for bytes held in memory.</summary>
        internal string FilePath { get; }

        internal long Length { get; }

        internal static MultipartSegment FromBytes(byte[] data) => new MultipartSegment(data, null, data.Length);

        /// <summary>
        /// Reads the current length of the file from an open handle, as <see cref="MultipartReadStream"/>
        /// does when it checks it: <see cref="FileInfo.Length"/> of a symbolic link is the length of the
        /// link, not of the file it points to.
        /// </summary>
        /// <param name="path">The file.</param>
        /// <param name="share">What other handles may do to the file while its length is read.</param>
        internal static MultipartSegment FromFile(string path, FileShare share = FileShare.Read)
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, share, bufferSize: 1);
            return new MultipartSegment(null, path, file.Length);
        }
    }

    /// <summary>
    /// Finds <c>"--" + boundary</c> at the start of a part's content or right after a line feed, where a
    /// parser reads it as a delimiter line (RFC 2046 section 5.1.1). Keeps its state between calls, so the
    /// content can be fed in chunks. A mutable struct: use it from a local or a non-readonly field.
    /// </summary>
    internal struct MultipartDelimiterScanner
    {
        private readonly byte[] _delimiter;

        // Delimiter bytes matched since the last line start; -1 when this line cannot match any more.
        private int _matched;

        internal MultipartDelimiterScanner(byte[] delimiter)
        {
            _delimiter = delimiter;
            _matched = 0;
        }

        /// <summary>Returns <c>true</c> when the delimiter is complete within the bytes fed so far.</summary>
        internal bool Feed(ReadOnlySpan<byte> bytes)
        {
            var i = 0;
            while (i < bytes.Length)
            {
                if (_matched < 0)
                {
                    var lineFeed = bytes.Slice(i).IndexOf((byte)'\n');
                    if (lineFeed < 0)
                        return false;

                    i += lineFeed + 1;
                    _matched = 0;
                }
                else if (bytes[i] == _delimiter[_matched])
                {
                    i++;
                    if (++_matched == _delimiter.Length)
                        return true;
                }
                else
                {
                    // bchars contain no line feed, so a new match can only start after the next one. This
                    // byte is looked at again: it may be that line feed.
                    _matched = -1;
                }
            }

            return false;
        }
    }
}
