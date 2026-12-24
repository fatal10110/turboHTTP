using System;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Testing
{
    public sealed partial class RecordReplayTransport
    {
        private static RecordingErrorDto ToErrorDto(UHttpError error)
        {
            if (error == null)
                return null;

            return new RecordingErrorDto
            {
                Type = error.Type.ToString(),
                Message = error.Message,
                StatusCode = error.StatusCode.HasValue ? (int?)error.StatusCode.Value : null
            };
        }

        private static UHttpError ToError(RecordingErrorDto error)
        {
            if (error == null)
                return null;

            if (!Enum.TryParse(error.Type, ignoreCase: true, out UHttpErrorType parsedType))
                parsedType = UHttpErrorType.Unknown;

            HttpStatusCode? statusCode = null;
            if (error.StatusCode.HasValue)
                statusCode = (HttpStatusCode)error.StatusCode.Value;

            return new UHttpError(parsedType, error.Message ?? "Unknown replay error", statusCode: statusCode);
        }

        private static bool TryDequeue(
            ConcurrentDictionary<string, ConcurrentQueue<ReplayNode>> source,
            string key,
            out RecordingEntryDto entry)
        {
            entry = null;
            if (!source.TryGetValue(key, out var queue))
                return false;

            while (queue.TryDequeue(out var node))
            {
                if (node.TryConsume())
                {
                    entry = node.Entry;
                    return true;
                }
            }

            return false;
        }

        // Sensitive header values in match keys are stored only as HMAC-SHA256 under the per-recording
        // salt, so the recording file never holds the raw credential (#93). The salt is in the file too,
        // so a low-entropy value can be guessed from the HMAC (documented on MatchHeaderNames, #1079).
        private static string ComputeKeyedValueHash(string value, byte[] key)
        {
            using var hmac = new HMACSHA256(key);
            return "hmac-sha256:" + ToLowerHex(hmac.ComputeHash(Utf8.GetBytes(value ?? string.Empty)));
        }

        private const string BodyNotComparedNote =
            "The request body was not compared (body-not-compared): it is a non-replayable stream, which cannot be " +
            "read without consuming what is sent, or a JSON, form or multipart body that would be hashed unredacted, " +
            "because it is stream-backed, has a content coding that cannot be decoded, names several media types, or " +
            "cannot be parsed and has a content coding or no media type. " +
            "Send it as an in-memory body, uncoded or gzip/deflate-coded within MaxRecordBytes, with one " +
            "Content-Type to have it compared.";

        // Appended to a Warn/Relaxed mismatch of a replay-only transport (#1073).
        private const string NoInnerTransportNote =
            "No inner transport to fall back to: the request fails as under Strict.";

        // Without a salt (recordings written before #93) the request body hash is plain SHA-256; with one
        // it is HMAC-SHA256 under the salt. The salt is stored in the recording file, so the HMAC hides
        // nothing from someone holding the file: callers pass the redacted body, so redacted values never
        // enter the digest (#1079). The whole body is hashed, in place when it is array-backed and otherwise
        // through a pooled chunk, never copied whole (#1077, #1080).
        private static string ComputeBodyHash(ReadOnlyMemory<byte> body, byte[] key)
        {
            if (body.IsEmpty)
                return EmptyBodyHash;

            using var algorithm = CreateBodyHashAlgorithm(key);
            if (MemoryMarshal.TryGetArray(body, out var segment) && segment.Array != null)
            {
                AppendToBodyHash(algorithm, segment.Array, segment.Offset, segment.Count);
            }
            else
            {
                var chunk = ByteArrayPool.Rent(DrainChunkBytes);
                try
                {
                    for (int offset = 0; offset < body.Length; offset += DrainChunkBytes)
                    {
                        var count = Math.Min(DrainChunkBytes, body.Length - offset);
                        body.Span.Slice(offset, count).CopyTo(chunk);
                        AppendToBodyHash(algorithm, chunk, 0, count);
                    }
                }
                finally
                {
                    ByteArrayPool.Return(chunk);
                }
            }

            return FinishBodyHash(algorithm, key);
        }

        // Body hash of a request whose body is not in memory (#1080). A replayable body (a file, a seekable
        // stream, a factory) is read through its own read session, which rewinds or recreates the stream, and
        // hashed in DrainChunkBytes chunks, up to its declared length. A non-replayable body is not read: that
        // would consume what the inner transport sends. A JSON, form or multipart body is not read either: the
        // salt is in the recording file, so hashing it unredacted would let its redacted values be guessed (#1079).
        // Without a media type, a coded body counts as such a body, and any other one is examined while it is read: it
        // is not compared once its first characters show JSON (#1859), or when its end shows it is a form with a
        // sensitive field, whose hash is then dropped (#1872).
        private async ValueTask<string> ComputeStreamingBodyHashAsync(UHttpRequest request, CancellationToken ct)
        {
            var content = request.Content;
            if (content.Replayability == RequestBodyReplayability.NonReplayable)
                return BodyNotComparedHash;

            var kind = ClassifyContentType(request.Headers, out _);
            var needsRedaction = BodyNeedsRedaction(kind);
            var probeContent = needsRedaction && kind == RedactableBodyKind.Unknown &&
                               GetContentCodings(request.Headers) == null;
            if (needsRedaction && !probeContent)
                return BodyNotComparedHash;

            try
            {
                return await HashReadSessionAsync(content, _keySalt, probeContent, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // One clause (#320). A body that cannot be read is a request failure (error model: UHttpException);
                // cancellation and an error that already has a type pass through unchanged.
                if (ex is OperationCanceledException || ex is UHttpException)
                    throw;

                throw new UHttpException(new UHttpError(
                    UHttpErrorType.Unknown,
                    "RecordReplayTransport could not read the request body to hash it for the match key: " + ex.Message,
                    ex));
            }
        }

        private async ValueTask<string> HashReadSessionAsync(
            UHttpRequestBody content,
            byte[] key,
            bool probeContent,
            CancellationToken ct)
        {
            using var session = await content.OpenReadSessionAsync(ct).ConfigureAwait(false);
            using var algorithm = CreateBodyHashAlgorithm(key);
            var limit = session.ContentLength ?? long.MaxValue;
            var chunk = ByteArrayPool.Rent(DrainChunkBytes);
            try
            {
                long total = 0;
                var probe = new UntypedBodyProbe(_redactionPolicy);
                while (total < limit)
                {
                    var want = (int)Math.Min(DrainChunkBytes, limit - total);
                    var read = await session.ReadAsync(chunk.AsMemory(0, want), ct).ConfigureAwait(false);
                    if (read <= 0)
                        break;

                    if (probeContent)
                    {
                        probe.Read(chunk.AsSpan(0, read));
                        if (probe.Kind == RedactableBodyKind.Json)
                            return BodyNotComparedHash;
                    }

                    AppendToBodyHash(algorithm, chunk, 0, read);
                    total += read;
                }

                if (probe.Kind != RedactableBodyKind.None)
                    return BodyNotComparedHash;

                return total == 0 ? EmptyBodyHash : FinishBodyHash(algorithm, key);
            }
            finally
            {
                ByteArrayPool.Return(chunk);
            }
        }

        private static HashAlgorithm CreateBodyHashAlgorithm(byte[] key)
        {
            try
            {
                return key != null ? new HMACSHA256(key) : (HashAlgorithm)SHA256.Create();
            }
            catch (Exception ex)
            {
                throw HashProviderUnavailable(ex);
            }
        }

        private static void AppendToBodyHash(HashAlgorithm algorithm, byte[] buffer, int offset, int count)
        {
            try
            {
                algorithm.TransformBlock(buffer, offset, count, null, 0);
            }
            catch (Exception ex)
            {
                throw HashProviderUnavailable(ex);
            }
        }

        private static string FinishBodyHash(HashAlgorithm algorithm, byte[] key)
        {
            byte[] hash;
            try
            {
                algorithm.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                hash = algorithm.Hash;
            }
            catch (Exception ex)
            {
                throw HashProviderUnavailable(ex);
            }

            return (key != null ? "hmac-sha256:" : "sha256:") + ToLowerHex(hash);
        }

        private static InvalidOperationException HashProviderUnavailable(Exception ex)
        {
            return new InvalidOperationException(
                "Failed to compute request body hash with SHA-256. " +
                "This usually means the hashing provider was stripped or unavailable on this platform. " +
                "Add SHA256 preservation guidance from Runtime/Testing/link.xml.",
                ex);
        }

        private static string ToLowerHex(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0)
                return string.Empty;

            var chars = new char[bytes.Length * 2];
            int index = 0;
            for (int i = 0; i < bytes.Length; i++)
            {
                var b = bytes[i];
                chars[index++] = ToHexNibble(b >> 4);
                chars[index++] = ToHexNibble(b & 0x0F);
            }
            return new string(chars);
        }

        private static char ToHexNibble(int value)
        {
            return (char)(value < 10 ? ('0' + value) : ('a' + (value - 10)));
        }
    }
}
