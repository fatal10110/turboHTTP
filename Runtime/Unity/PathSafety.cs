using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using UnityEngine;

namespace TurboHTTP.Unity
{
    /// <summary>
    /// Optional integrity and write behavior controls for Unity file helpers.
    /// </summary>
    public sealed class UnityAtomicWriteOptions
    {
        /// <summary>
        /// Optional expected SHA-256 checksum (hex, case-insensitive).
        /// </summary>
        public string ExpectedSha256Hex { get; set; }

        /// <summary>
        /// Optional additional integrity predicate.
        /// Return false to reject the write. It receives the whole payload, so the streaming download
        /// helpers read the downloaded file back into memory to call it, bounded by
        /// <c>UHttpClientOptions.MaxBufferedResponseBodySize</c>; prefer
        /// <see cref="ExpectedSha256Hex"/>, which is verified while streaming, or
        /// <see cref="IntegrityStreamValidator"/>, which has no such limit.
        /// </summary>
        public Func<ReadOnlyMemory<byte>, bool> IntegrityValidator { get; set; }

        /// <summary>
        /// Optional additional integrity check that reads the payload as a stream, so a custom check of a
        /// large download (a signature, a container format) never holds it all in memory. Return false to
        /// reject the write.
        /// <para>The stream is read-only, seekable, positioned at the start and valid only until the
        /// returned task completes; the caller of this delegate disposes it. The streaming download helpers
        /// pass the complete temporary file, before it is moved to the destination;
        /// <see cref="PathSafety.WriteAtomicAsync(string, ReadOnlyMemory{byte}, UnityAtomicWriteOptions, CancellationToken)"/>
        /// passes the payload, before anything is written. The token is the write's own. An exception fails
        /// the write and leaves the destination untouched, like a rejection. It runs after
        /// <see cref="ExpectedSha256Hex"/> matched and before <see cref="IntegrityValidator"/>, possibly on
        /// a thread-pool thread: do not use the Unity API in it.</para>
        /// </summary>
        public Func<Stream, CancellationToken, Task<bool>> IntegrityStreamValidator { get; set; }

        /// <summary>
        /// When true, fail instead of falling back to the non-atomic replacement when the platform's
        /// atomic replace fails. The fallback never deletes the existing destination: it renames it to
        /// a <c>&lt;name&gt;.bak-&lt;id&gt;</c> sibling, moves the new file into place and restores the
        /// previous file if that move fails, so the previous content survives every failure (under the
        /// backup name if the process dies between the two renames).
        /// </summary>
        public bool RequireAtomicReplace { get; set; }
    }

    /// <summary>
    /// File operations used to promote a staged file; tests substitute failures (#992).
    /// </summary>
    internal class AtomicFileOps
    {
        internal static readonly AtomicFileOps Default = new AtomicFileOps();

        internal virtual void Replace(string sourcePath, string destinationPath)
        {
            File.Replace(sourcePath, destinationPath, null);
        }

        internal virtual void Move(string sourcePath, string destinationPath)
        {
            File.Move(sourcePath, destinationPath);
        }
    }

    /// <summary>
    /// Canonical path validation and atomic write helpers for Unity extension APIs.
    /// </summary>
    public static class PathSafety
    {
        private const string TempMarker = ".tmp-";
        private const string BackupMarker = ".bak-";
        private const int GeneratedIdLength = 32;

        // Temp and backup siblings staged by writes running in this process (full paths); the stale
        // sibling sweep skips them. Guarded by InFlightGate.
        private static readonly object InFlightGate = new object();
        private static readonly HashSet<string> InFlightSiblings =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Validates a Unity-relative output path before any root-path lookup occurs.
        /// </summary>
        public static void ValidateRelativePath(string relativePath, string parameterName)
        {
            if (string.IsNullOrWhiteSpace(relativePath))
            {
                throw new ArgumentException(
                    "Path cannot be null or empty.",
                    parameterName);
            }

            if (Path.IsPathRooted(relativePath))
            {
                throw new ArgumentException(
                    "Path must be relative to the selected Unity data directory.",
                    parameterName);
            }

            var decodedPath = Uri.UnescapeDataString(relativePath);
            if (ContainsTraversalSegment(decodedPath))
            {
                throw new ArgumentException(
                    "Path traversal is not allowed.",
                    parameterName);
            }

            // The target must name a file: a trailing separator or a path made only of "."
            // segments resolves to a directory (the selected root itself for "." or "./"), and the
            // atomic writers stage their temp file next to the target, i.e. outside the root (#991).
            if (EndsWithDirectorySeparator(relativePath) || NamesNoFile(relativePath))
            {
                throw new ArgumentException(
                    "Path must name a file inside the selected Unity data directory.",
                    parameterName);
            }
        }

        /// <summary>
        /// Resolves <paramref name="relativePath"/> under <paramref name="rootPath"/> and blocks traversal.
        /// The result is a file path strictly inside the root: a target equal to the root itself or
        /// ending in a directory separator throws <see cref="ArgumentException"/>.
        /// </summary>
        public static string ResolvePathWithinRoot(
            string rootPath,
            string relativePath,
            string parameterName)
        {
            if (string.IsNullOrWhiteSpace(rootPath))
            {
                throw new ArgumentException(
                    "Root path cannot be null or empty.",
                    nameof(rootPath));
            }

            ValidateRelativePath(relativePath, parameterName);

            var canonicalRoot = Path.GetFullPath(rootPath);
            var combined = Path.Combine(canonicalRoot, relativePath);
            var canonicalTarget = Path.GetFullPath(combined);

            if (!IsPathWithinRoot(canonicalRoot, canonicalTarget))
            {
                throw new ArgumentException(
                    "Path escapes the selected root directory.",
                    parameterName);
            }

            if (!IsStrictlyWithinRoot(canonicalRoot, canonicalTarget) ||
                EndsWithDirectorySeparator(canonicalTarget))
            {
                throw new ArgumentException(
                    "Path must name a file inside the selected root directory, not the root itself.",
                    parameterName);
            }

            return canonicalTarget;
        }

        /// <summary>
        /// Ensures the destination directory for <paramref name="filePath"/> exists.
        /// </summary>
        public static void EnsureDirectoryForFile(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException(
                    "File path cannot be null or empty.",
                    nameof(filePath));
            }

            var directory = Path.GetDirectoryName(filePath);
            if (string.IsNullOrEmpty(directory))
            {
                throw new InvalidOperationException(
                    $"Cannot determine destination directory for path '{filePath}'.");
            }

            if (!Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }
        }

        /// <summary>
        /// Writes to a temporary sibling path and then promotes to final path.
        /// <paramref name="finalPath"/> must name a file: a path ending in a directory separator or
        /// naming an existing directory throws <see cref="ArgumentException"/> before anything is
        /// written, since the temp sibling would otherwise be staged in that directory's parent.
        /// </summary>
        /// <remarks>
        /// <see cref="UnityAtomicWriteOptions.ExpectedSha256Hex"/>,
        /// <see cref="UnityAtomicWriteOptions.IntegrityStreamValidator"/> and
        /// <see cref="UnityAtomicWriteOptions.IntegrityValidator"/> run before anything is written, so a
        /// rejected payload never reaches the disk. Stale <c>&lt;name&gt;.tmp-&lt;id&gt;</c> siblings
        /// left by an earlier write that did not finish (a killed process) are removed first. The
        /// replace is atomic where the platform's <see cref="File.Replace(string, string, string)"/>
        /// succeeds; otherwise see <see cref="UnityAtomicWriteOptions.RequireAtomicReplace"/>.
        /// </remarks>
        public static Task WriteAtomicAsync(
            string finalPath,
            ReadOnlyMemory<byte> payload,
            UnityAtomicWriteOptions options,
            CancellationToken cancellationToken)
        {
            return WriteAtomicAsync(finalPath, payload, options, AtomicFileOps.Default, cancellationToken);
        }

        internal static async Task WriteAtomicAsync(
            string finalPath,
            ReadOnlyMemory<byte> payload,
            UnityAtomicWriteOptions options,
            AtomicFileOps fileOps,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(finalPath))
                throw new ArgumentException("Path cannot be null or empty.", nameof(finalPath));
            EnsureFileTarget(finalPath);

            options ??= new UnityAtomicWriteOptions();
            fileOps ??= AtomicFileOps.Default;

            // Verify before the first byte is written (#992): rejected bytes never land on disk.
            await ValidateIntegrityAsync(payload, options, cancellationToken).ConfigureAwait(false);

            EnsureDirectoryForFile(finalPath);
            SweepStaleSiblings(finalPath, TempMarker);

            var tempPath = CreateTempSiblingPath(finalPath);
            RegisterInFlight(tempPath);
            var promoted = false;

            try
            {
                await WriteBytesAsync(tempPath, payload, cancellationToken).ConfigureAwait(false);
                PromoteTempFile(tempPath, finalPath, options.RequireAtomicReplace, fileOps);
                promoted = true;
            }
            finally
            {
                if (!promoted)
                {
                    TryDeleteFile(tempPath);
                }

                UnregisterInFlight(tempPath);
            }

            SweepStaleSiblings(finalPath, BackupMarker);
        }

        /// <summary>
        /// Streams <paramref name="source"/> into a temporary sibling of <paramref name="finalPath"/>,
        /// verifies <see cref="UnityAtomicWriteOptions.ExpectedSha256Hex"/> incrementally while
        /// writing, and promotes the temp file only when every check passed (#1003). The temp file is
        /// deleted on mismatch, failure and cancellation; the destination is then untouched.
        /// A SHA-256 mismatch is a <see cref="UHttpChecksumException"/>, the base of the Files module's
        /// checksum exception; a rejecting validator is a <see cref="UHttpException"/> with
        /// <see cref="UHttpErrorType.Unknown"/>.
        /// <see cref="UnityAtomicWriteOptions.IntegrityStreamValidator"/> reads the temp file as a stream.
        /// <see cref="UnityAtomicWriteOptions.IntegrityValidator"/> takes the whole payload, so when
        /// it is set the written temp file is read back into memory, bounded by
        /// <paramref name="maxValidatorPayloadBytes"/> (0 = unlimited).
        /// </summary>
        internal static async Task WriteAtomicFromStreamAsync(
            string rootPath,
            string finalPath,
            Stream source,
            UnityAtomicWriteOptions options,
            long maxValidatorPayloadBytes,
            CancellationToken cancellationToken,
            AtomicFileOps fileOps = null)
        {
            if (string.IsNullOrWhiteSpace(finalPath))
                throw new ArgumentException("Path cannot be null or empty.", nameof(finalPath));
            if (source == null) throw new ArgumentNullException(nameof(source));

            options ??= new UnityAtomicWriteOptions();
            fileOps ??= AtomicFileOps.Default;

            // Assert containment before any directory is created or byte is written (#991): the
            // destination and the temp sibling (and so the safe-copy staging sibling, which shares
            // the temp's directory) must lie strictly inside the root.
            EnsureFileTarget(finalPath);
            var tempPath = CreateTempSiblingPath(finalPath);
            EnsureStagingWithinRoot(rootPath, finalPath, tempPath);
            EnsureDirectoryForFile(finalPath);
            SweepStaleSiblings(finalPath, TempMarker);
            RegisterInFlight(tempPath);
            var promoted = false;
            var expectedSha256 = options.ExpectedSha256Hex;
            var verifySha256 = !string.IsNullOrWhiteSpace(expectedSha256);

            try
            {
                long written;
                using (var sha256 = verifySha256 ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null)
                {
                    written = await StreamingFileWriter
                        .CopyToNewFileAsync(source, tempPath, sha256, cancellationToken)
                        .ConfigureAwait(false);

                    if (sha256 != null)
                    {
                        var actual = ToHex(sha256.GetHashAndReset());
                        if (!string.Equals(actual, NormalizeHex(expectedSha256), StringComparison.Ordinal))
                        {
                            throw new UHttpChecksumException("SHA256", expectedSha256.Trim(), actual);
                        }
                    }
                }

                if (options.IntegrityStreamValidator != null &&
                    !await RunStreamValidatorOnTempFileAsync(
                            tempPath,
                            options.IntegrityStreamValidator,
                            cancellationToken)
                        .ConfigureAwait(false))
                {
                    throw new UHttpException(new UHttpError(
                        UHttpErrorType.Unknown,
                        "Integrity verification failed: custom integrity stream validator rejected payload."));
                }

                if (options.IntegrityValidator != null)
                {
                    var payload = await ReadTempFileForValidatorAsync(
                            tempPath,
                            written,
                            maxValidatorPayloadBytes,
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (!options.IntegrityValidator(payload))
                    {
                        throw new UHttpException(new UHttpError(
                            UHttpErrorType.Unknown,
                            "Integrity verification failed: custom integrity validator rejected payload."));
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();
                PromoteTempFile(tempPath, finalPath, options.RequireAtomicReplace, fileOps);
                promoted = true;
            }
            finally
            {
                if (!promoted)
                {
                    TryDeleteFile(tempPath);
                }

                UnregisterInFlight(tempPath);
            }

            SweepStaleSiblings(finalPath, BackupMarker);
        }

        /// <summary>
        /// Computes SHA-256 hex digest for payload.
        /// </summary>
        public static string ComputeSha256Hex(ReadOnlyMemory<byte> payload)
        {
            using (var sha256 = SHA256.Create())
            {
                byte[] hash;
                if (MemoryMarshal.TryGetArray(payload, out var segment) && segment.Array != null)
                {
                    hash = sha256.ComputeHash(segment.Array, segment.Offset, segment.Count);
                }
                else
                {
                    hash = sha256.ComputeHash(payload.ToArray());
                }

                return ToHex(hash);
            }
        }

        /// <summary>
        /// Whether <paramref name="canonicalTarget"/> is <paramref name="canonicalRoot"/> itself or lies below it.
        /// </summary>
        /// <remarks>
        /// Compares the path text only: it touches no file and resolves no symbolic link. Pass full, already
        /// canonicalized paths; the answer says nothing about where a link inside the root leads.
        /// </remarks>
        /// <param name="canonicalRoot">The full path of the root directory.</param>
        /// <param name="canonicalTarget">The full path to check.</param>
        /// <returns>
        /// <see langword="false"/> when the target is outside the root, or when either path is null, empty or
        /// whitespace.
        /// </returns>
        public static bool IsPathWithinRoot(string canonicalRoot, string canonicalTarget)
        {
            if (string.IsNullOrWhiteSpace(canonicalRoot) || string.IsNullOrWhiteSpace(canonicalTarget))
                return false;

            var relative = Path.GetRelativePath(canonicalRoot, canonicalTarget);
            if (string.IsNullOrEmpty(relative) ||
                string.Equals(relative, ".", StringComparison.Ordinal))
            {
                return true;
            }

            if (Path.IsPathRooted(relative))
                return false;

            if (string.Equals(relative, "..", StringComparison.Ordinal))
                return false;

            return !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                   !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
        }

        private static async Task ValidateIntegrityAsync(
            ReadOnlyMemory<byte> payload,
            UnityAtomicWriteOptions options,
            CancellationToken cancellationToken)
        {
            if (!string.IsNullOrWhiteSpace(options.ExpectedSha256Hex))
            {
                var actual = ComputeSha256Hex(payload);
                if (!string.Equals(
                    NormalizeHex(actual),
                    NormalizeHex(options.ExpectedSha256Hex),
                    StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        "Integrity verification failed: SHA-256 checksum mismatch.");
                }
            }

            if (options.IntegrityStreamValidator != null)
            {
                var segment = MemoryMarshal.TryGetArray(payload, out var array) && array.Array != null
                    ? array
                    : new ArraySegment<byte>(payload.ToArray());
                using (var stream = new MemoryStream(segment.Array, segment.Offset, segment.Count, writable: false))
                {
                    if (!await options.IntegrityStreamValidator(stream, cancellationToken).ConfigureAwait(false))
                    {
                        throw new InvalidOperationException(
                            "Integrity verification failed: custom integrity stream validator rejected payload.");
                    }
                }
            }

            if (options.IntegrityValidator != null && !options.IntegrityValidator(payload))
            {
                throw new InvalidOperationException(
                    "Integrity verification failed: custom integrity validator rejected payload.");
            }
        }

        private static async Task<bool> RunStreamValidatorOnTempFileAsync(
            string tempPath,
            Func<Stream, CancellationToken, Task<bool>> validator,
            CancellationToken cancellationToken)
        {
            // Closed before the promotion: an open handle would make the rename fail on Windows.
            using (var file = new FileStream(
                tempPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                StreamingFileWriter.TransferBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                return await validator(file, cancellationToken).ConfigureAwait(false);
            }
        }

        private static async Task<byte[]> ReadTempFileForValidatorAsync(
            string tempPath,
            long length,
            long maxBytes,
            CancellationToken cancellationToken)
        {
            if ((maxBytes > 0 && length > maxBytes) || length > int.MaxValue)
            {
                throw new UHttpException(new UHttpError(
                    UHttpErrorType.Unknown,
                    "Integrity verification failed: the custom integrity validator needs the whole payload " +
                    "in memory and the " + length + "-byte body exceeds the buffered limit (" +
                    "UHttpClientOptions.MaxBufferedResponseBodySize)."));
            }

            var payload = new byte[length];
            using (var file = new FileStream(
                tempPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                StreamingFileWriter.TransferBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var total = 0;
                while (total < payload.Length)
                {
                    var read = await file.ReadAsync(
                            payload.AsMemory(total, payload.Length - total),
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (read == 0)
                        break;
                    total += read;
                }

                if (total != payload.Length || file.Length != payload.Length)
                {
                    throw new IOException("The downloaded temp file changed before integrity validation.");
                }
            }

            return payload;
        }

        private static async Task WriteBytesAsync(
            string path,
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken)
        {
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (!payload.IsEmpty)
                {
                    if (MemoryMarshal.TryGetArray(payload, out var segment) && segment.Array != null)
                    {
                        await file.WriteAsync(
                                segment.Array,
                                segment.Offset,
                                segment.Count,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        var copy = payload.ToArray();
                        await file.WriteAsync(copy, 0, copy.Length, cancellationToken).ConfigureAwait(false);
                    }
                }

                file.Flush();
            }
        }

        private static void PromoteTempFile(
            string tempPath,
            string finalPath,
            bool requireAtomicReplace,
            AtomicFileOps fileOps)
        {
            try
            {
                if (!File.Exists(finalPath))
                {
                    fileOps.Move(tempPath, finalPath);
                    return;
                }

                fileOps.Replace(tempPath, finalPath);
            }
            catch (Exception ex) when (!requireAtomicReplace)
            {
                BackupPromote(tempPath, finalPath, ex, fileOps);
            }
        }

        // Non-atomic fallback (#992): the destination is renamed aside, never deleted, until the new
        // file is in place, and a failed move renames it back. A process killed between the two
        // renames leaves the previous file whole under <name>.bak-<id>; only a later successful write
        // of the same destination removes that backup.
        private static void BackupPromote(
            string tempPath,
            string finalPath,
            Exception rootCause,
            AtomicFileOps fileOps)
        {
            string backupPath = null;
            try
            {
                if (File.Exists(finalPath))
                {
                    backupPath = CreateSiblingPath(finalPath, BackupMarker);
                    RegisterInFlight(backupPath);
                    fileOps.Move(finalPath, backupPath);
                }

                try
                {
                    fileOps.Move(tempPath, finalPath);
                }
                catch
                {
                    if (backupPath != null)
                        TryRestoreBackup(backupPath, finalPath, fileOps);
                    throw;
                }

                if (backupPath != null)
                    TryDeleteFile(backupPath);
            }
            finally
            {
                if (backupPath != null)
                    UnregisterInFlight(backupPath);
            }

            Debug.LogWarning(
                "[TurboHTTP] Atomic replace fallback path used for '" +
                finalPath +
                "'. Cause: " +
                rootCause.Message);
        }

        private static void TryRestoreBackup(string backupPath, string finalPath, AtomicFileOps fileOps)
        {
            try
            {
                fileOps.Move(backupPath, finalPath);
            }
            catch
            {
                // The previous file stays whole under the backup name; the caller sees the move failure.
            }
        }

        private static string CreateTempSiblingPath(string path)
        {
            return CreateSiblingPath(path, TempMarker);
        }

        private static string CreateSiblingPath(string path, string marker)
        {
            var directory = Path.GetDirectoryName(path);
            var fileName = Path.GetFileName(path);
            var siblingName = fileName + marker + Guid.NewGuid().ToString("N");
            return Path.Combine(directory ?? string.Empty, siblingName);
        }

        // Removes <name><marker><32 hex> siblings of finalPath that an earlier write left behind when
        // its process died before cleanup ran (#992). Siblings of a write still running in this process
        // are kept. Best effort: a sibling that cannot be listed or deleted is retried on the next write.
        private static void SweepStaleSiblings(string finalPath, string marker)
        {
            var fullPath = Path.GetFullPath(finalPath);
            var directory = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrEmpty(directory))
                return;

            var prefix = Path.GetFileName(fullPath) + marker;
            string[] candidates;
            try
            {
                if (!Directory.Exists(directory))
                    return;

                candidates = Directory.GetFiles(directory, prefix + "*", SearchOption.TopDirectoryOnly);
            }
            catch
            {
                return;
            }

            for (var i = 0; i < candidates.Length; i++)
            {
                var candidate = Path.GetFullPath(candidates[i]);
                if (!IsGeneratedSiblingName(Path.GetFileName(candidate), prefix) || IsInFlight(candidate))
                    continue;

                TryDeleteFile(candidate);
            }
        }

        // The listing pattern can over-match (a file name may hold wildcard characters), so only
        // names this class generates qualify: the exact prefix followed by a 32-digit lowercase hex id.
        private static bool IsGeneratedSiblingName(string name, string prefix)
        {
            if (name == null ||
                name.Length != prefix.Length + GeneratedIdLength ||
                !name.StartsWith(prefix, StringComparison.Ordinal))
            {
                return false;
            }

            for (var i = prefix.Length; i < name.Length; i++)
            {
                var c = name[i];
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                    return false;
            }

            return true;
        }

        private static void RegisterInFlight(string path)
        {
            var key = Path.GetFullPath(path);
            lock (InFlightGate)
            {
                InFlightSiblings.Add(key);
            }
        }

        private static void UnregisterInFlight(string path)
        {
            var key = Path.GetFullPath(path);
            lock (InFlightGate)
            {
                InFlightSiblings.Remove(key);
            }
        }

        private static bool IsInFlight(string fullPath)
        {
            lock (InFlightGate)
            {
                return InFlightSiblings.Contains(fullPath);
            }
        }

        private static void EnsureStagingWithinRoot(string rootPath, string finalPath, string tempPath)
        {
            if (string.IsNullOrWhiteSpace(rootPath))
                throw new ArgumentException("Root path cannot be null or empty.", nameof(rootPath));

            var canonicalRoot = Path.GetFullPath(rootPath);
            if (!IsStrictlyWithinRoot(canonicalRoot, Path.GetFullPath(finalPath)) ||
                !IsStrictlyWithinRoot(canonicalRoot, Path.GetFullPath(tempPath)))
            {
                throw new ArgumentException(
                    "Destination and temporary paths must lie inside the selected root directory.",
                    nameof(finalPath));
            }
        }

        private static void EnsureFileTarget(string finalPath)
        {
            if (EndsWithDirectorySeparator(finalPath) || Directory.Exists(finalPath))
            {
                throw new ArgumentException(
                    "Destination path must name a file, not a directory.",
                    nameof(finalPath));
            }
        }

        private static bool IsStrictlyWithinRoot(string canonicalRoot, string canonicalTarget)
        {
            if (!IsPathWithinRoot(canonicalRoot, canonicalTarget))
                return false;

            var relative = Path.GetRelativePath(canonicalRoot, canonicalTarget);
            return !string.IsNullOrEmpty(relative) &&
                   !string.Equals(relative, ".", StringComparison.Ordinal);
        }

        // Both separators on every platform: a trailing '\\' never names a portable file.
        private static bool EndsWithDirectorySeparator(string path)
        {
            if (string.IsNullOrEmpty(path))
                return false;

            var last = path[path.Length - 1];
            return last == '/' || last == '\\' ||
                   last == Path.DirectorySeparatorChar ||
                   last == Path.AltDirectorySeparatorChar;
        }

        private static bool NamesNoFile(string path)
        {
            var segments = path.Split('/', '\\');
            for (var i = 0; i < segments.Length; i++)
            {
                var segment = segments[i];
                if (segment.Length != 0 && !string.Equals(segment, ".", StringComparison.Ordinal))
                    return false;
            }

            return true;
        }

        private static bool ContainsTraversalSegment(string path)
        {
            if (string.IsNullOrEmpty(path))
                return false;

            var normalized = path
                .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);

            var segments = normalized.Split(Path.DirectorySeparatorChar);
            for (var i = 0; i < segments.Length; i++)
            {
                if (string.Equals(segments[i], "..", StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        private static string NormalizeHex(string hex)
        {
            return hex.Trim().ToUpperInvariant();
        }

        private static string ToHex(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0)
                return string.Empty;

            var chars = new char[bytes.Length * 2];
            const string Alphabet = "0123456789ABCDEF";

            for (var i = 0; i < bytes.Length; i++)
            {
                var b = bytes[i];
                chars[i * 2] = Alphabet[b >> 4];
                chars[(i * 2) + 1] = Alphabet[b & 0xF];
            }

            return new string(chars);
        }

        private static void TryDeleteFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;

            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }
}
