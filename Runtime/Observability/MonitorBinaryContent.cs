using System;
using System.Collections.Generic;
using TurboHTTP.Core;

namespace TurboHTTP.Observability
{
    /// <summary>
    /// The one binary-body classifier of the Observability module (#1057): the live capture limit
    /// (<see cref="MonitorSettings.GetBufferedResponseCaptureLimit"/>), the stored
    /// <see cref="HttpMonitorEvent.IsResponseBodyBinary"/> classification, the Monitor body preview and the
    /// logging body preview all read this table and this sample size, so they cannot disagree.
    /// </summary>
    internal static class MonitorBinaryContent
    {
        /// <summary>Leading body bytes searched for a NUL byte when the Content-Type does not decide.</summary>
        internal const int DetectionSampleBytes = 512;

        /// <summary>
        /// Substrings that mark a textual media type. Checked before the binary entries, so a structured
        /// suffix such as <c>application/vnd.unity+json</c> stays text.
        /// </summary>
        private static readonly string[] TextMarkersTable =
        {
            "json",
            "xml",
            "javascript",
            "graphql",
            "x-www-form-urlencoded",
        };

        /// <summary>Media-type prefixes whose bodies are binary.</summary>
        private static readonly string[] BinaryPrefixesTable =
        {
            "image/",
            "video/",
            "audio/",
            "font/",
        };

        /// <summary>Media types (matched as substrings) whose bodies are binary.</summary>
        private static readonly string[] BinaryMarkersTable =
        {
            "application/octet-stream",
            "application/x-protobuf",
            "application/vnd.unity",
            "application/pdf",
            "application/zip",
            "application/gzip",
            "application/wasm",
        };

        /// <summary>Substrings that mark a textual media type (read-only view; tests cover every entry).</summary>
        internal static IReadOnlyList<string> TextMarkers => TextMarkersTable;

        /// <summary>Media-type prefixes whose bodies are binary.</summary>
        internal static IReadOnlyList<string> BinaryPrefixes => BinaryPrefixesTable;

        /// <summary>Media types (matched as substrings) whose bodies are binary.</summary>
        internal static IReadOnlyList<string> BinaryMarkers => BinaryMarkersTable;

        /// <summary>
        /// <c>true</c> for media types whose bodies are not text (images, audio, archives, octet streams,
        /// WebAssembly, ...). <c>null</c>, empty, <c>text/*</c> and the <see cref="TextMarkers"/> are not binary.
        /// </summary>
        internal static bool IsBinaryContentType(string contentType)
        {
            if (string.IsNullOrEmpty(contentType))
                return false;

            if (contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
                return false;

            for (var i = 0; i < TextMarkersTable.Length; i++)
            {
                if (contentType.IndexOf(TextMarkersTable[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return false;
            }

            for (var i = 0; i < BinaryPrefixesTable.Length; i++)
            {
                if (contentType.StartsWith(BinaryPrefixesTable[i], StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            for (var i = 0; i < BinaryMarkersTable.Length; i++)
            {
                if (contentType.IndexOf(BinaryMarkersTable[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Classifies the Content-Type of live response headers in the same string form the captured event
        /// stores: several field lines joined with <c>", "</c>, as <see cref="MonitorEventBuilder"/> copies them.
        /// </summary>
        internal static bool HasBinaryContentType(HttpHeaders headers)
        {
            return headers != null && IsBinaryContentType(headers.GetCombined("Content-Type"));
        }

        /// <summary>Classifies the Content-Type of captured (copied) headers.</summary>
        internal static bool HasBinaryContentType(IReadOnlyDictionary<string, string> headers)
        {
            return headers != null
                && headers.TryGetValue("Content-Type", out var contentType)
                && IsBinaryContentType(contentType);
        }

        /// <summary><c>true</c> when the first <see cref="DetectionSampleBytes"/> of <paramref name="body"/> hold a NUL byte.</summary>
        internal static bool SampleContainsNul(ReadOnlySpan<byte> body)
        {
            var sampleLength = Math.Min(body.Length, DetectionSampleBytes);
            return body.Slice(0, sampleLength).IndexOf((byte)0) >= 0;
        }

        /// <summary>
        /// Payload heuristic of the captured bodies: a non-empty body is binary when its Content-Type is
        /// (<see cref="IsBinaryContentType"/>) or its detection sample holds a NUL byte.
        /// </summary>
        internal static bool IsLikelyBinaryPayload(
            ReadOnlyMemory<byte> body,
            IReadOnlyDictionary<string, string> headers)
        {
            if (body.IsEmpty)
                return false;

            return HasBinaryContentType(headers) || SampleContainsNul(body.Span);
        }
    }
}
