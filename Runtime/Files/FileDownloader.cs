using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Files
{
    /// <summary>
    /// Progress information for file downloads.
    /// <para>While the body is written to disk, the first write is reported at once and later ones
    /// at most every 100 ms. A successful download then makes exactly one final report, after the
    /// file is verified and at its destination: only there <see cref="BytesDownloaded"/> reaches
    /// <see cref="TotalBytes"/>, and both are the size of the file. A failed or cancelled download
    /// makes no final report.</para>
    /// <para>Each report is a new object that the downloader never changes or reuses, so a handler
    /// may keep it.</para>
    /// </summary>
    public class DownloadProgress
    {
        /// <summary>
        /// Bytes of the file on disk so far, including the partial a resumed download continued.
        /// </summary>
        public long BytesDownloaded { get; set; }

        /// <summary>
        /// Expected size of the complete file: the resumed partial plus the response's
        /// <c>Content-Length</c>; 0 when the response has no valid <c>Content-Length</c>. The final
        /// report of a successful download always has the size of the file.
        /// </summary>
        public long TotalBytes { get; set; }

        /// <summary>
        /// <see cref="BytesDownloaded"/> as a percentage of <see cref="TotalBytes"/> (0 to 100);
        /// 0 while <see cref="TotalBytes"/> is unknown.
        /// </summary>
        public float Percentage => TotalBytes > 0 ? (float)BytesDownloaded / TotalBytes * 100f : 0f;

        /// <summary>
        /// Time since the download started, measured with a monotonic clock
        /// (<see cref="System.Diagnostics.Stopwatch"/>), so a wall-clock change does not affect it.
        /// </summary>
        public TimeSpan Elapsed { get; set; }

        /// <summary>
        /// Average transfer rate of this call in bytes per second: bytes received by this call
        /// (a resumed partial is not counted) divided by <see cref="Elapsed"/>; 0 before any time
        /// has elapsed.
        /// </summary>
        public double SpeedBytesPerSecond { get; set; }
    }

    /// <summary>
    /// Options for file downloads.
    /// <para><see cref="FileDownloader.DownloadFileAsync"/> reads every option once, when it is
    /// called: changing an instance while a download runs (for example from the
    /// <see cref="Progress"/> callback) affects only later downloads.</para>
    /// </summary>
    public class DownloadOptions
    {
        /// <summary>
        /// Resume an interrupted download from its <c>.part</c> file when the server's strong
        /// validator still matches. Defaults to <c>true</c>.
        /// </summary>
        public bool EnableResume { get; set; } = true;

        /// <summary>
        /// Caller-chosen name of the resource, used instead of the URL to decide whether a partial
        /// may be resumed. Set it when the URL of one file changes between attempts, for example a
        /// signed URL with a new signature or expiry each time. <c>null</c> or empty means unset:
        /// only a partial started with the same URL is resumed. Defaults to <c>null</c>.
        /// <para>The key must identify exactly one resource, such as an object's bucket and path or
        /// a content id. Strong validators are unique only within one resource (RFC 9110 section
        /// 8.8.1), so two files that share a key, a destination and a validator could be spliced
        /// into one. The server must still repeat the stored strong validator; set
        /// <see cref="ExpectedSha256"/> as well when the hash is known.</para>
        /// <para>Keys are compared exactly (case-sensitively). A partial started with a key is
        /// resumed only with that key, and one started without a key only without one. The key is
        /// stored next to the partial as a SHA-256 hash, never as text, and is not sent to the
        /// server. It has no effect when <see cref="EnableResume"/> is <c>false</c>.</para>
        /// </summary>
        public string ResumeKey { get; set; }

        /// <summary>
        /// Flush the complete <c>.part</c> file to stable storage before it is renamed to the
        /// destination. Defaults to <c>true</c>.
        /// <para>Durability: with <c>true</c>, the file's bytes are written through the operating
        /// system cache (<see cref="FileStream.Flush(bool)"/> with <c>true</c>: <c>fsync</c> on
        /// POSIX, <c>FlushFileBuffers</c> on Windows) before the rename, so a power loss or OS
        /// crash after the download returned cannot leave the destination with missing or zeroed
        /// contents. The rename itself and its directory entry are not flushed (netstandard2.1 has
        /// no directory sync): after such a crash the destination can still be the previous file
        /// or absent, with the complete <c>.part</c> left next to it. The validator sidecar is not
        /// flushed. A crash of only the application (not the OS) never needs this flush.</para>
        /// <para>With <c>false</c>, the rename may reach the disk before the data, which some file
        /// systems allow; the flush costs one synchronous disk sync per completed download, which
        /// can take tens of milliseconds on mobile storage.</para>
        /// </summary>
        public bool FlushToDisk { get; set; } = true;

        /// <summary>
        /// Obsolete: setting <see cref="ExpectedSha256"/> or <see cref="ExpectedMd5"/> turns
        /// verification on by itself, so this flag is no longer needed.
        /// <para>Setting it to <c>true</c> without an expected hash throws
        /// <see cref="ArgumentException"/> from
        /// <see cref="FileDownloader.DownloadFileAsync"/>, because there is nothing to verify
        /// against. Setting it to <c>false</c> does not turn off verification of an expected
        /// hash.</para>
        /// </summary>
        [Obsolete("Setting ExpectedSha256 or ExpectedMd5 enables verification; this flag is no longer needed.")]
        public bool VerifyChecksum { get; set; }

        /// <summary>
        /// Expected MD5 of the complete file as hex (case-insensitive). When set, the download is
        /// verified and a mismatch throws <see cref="ChecksumMismatchException"/>. MD5 is not
        /// collision-resistant: prefer <see cref="ExpectedSha256"/>; keep this only for existing
        /// manifests that publish MD5. <c>null</c> or empty means unset.
        /// </summary>
        public string ExpectedMd5 { get; set; }

        /// <summary>
        /// Expected SHA-256 of the complete file as hex (case-insensitive). When set, the download
        /// is verified before it is moved to the destination, and a mismatch deletes the partial
        /// and throws <see cref="ChecksumMismatchException"/>. <c>null</c> or empty means unset.
        /// </summary>
        public string ExpectedSha256 { get; set; }

        /// <summary>
        /// Receives progress as bytes are written to disk, at most every 100 ms, and one final report
        /// after the file is at its destination (see <see cref="DownloadProgress"/>); <c>null</c> for
        /// none. <see cref="IProgress{T}.Report"/> is called on the download's own flow: a slow
        /// handler slows the download, and an exception it throws fails the call. When the final
        /// report throws, the complete file is already at the destination and stays there.
        /// </summary>
        public IProgress<DownloadProgress> Progress { get; set; }

        private long _maxBytes;

        /// <summary>
        /// Maximum size, in bytes, of the downloaded file, including a resumed partial. A response
        /// whose <c>Content-Length</c> (added to the resumed partial) or <c>Content-Range</c>
        /// complete length is larger is rejected before anything is written; a body that grows past
        /// the limit while streaming is stopped before the excess bytes reach the disk. Either way
        /// <see cref="FileDownloader.DownloadFileAsync"/> throws a <see cref="UHttpException"/> with
        /// <see cref="UHttpErrorType.NetworkError"/> and deletes the partial file and its validator
        /// sidecar, also when <see cref="EnableResume"/> is set. Defaults to 0, which means unlimited.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
        public long MaxBytes
        {
            get => _maxBytes;
            set
            {
                if (value < 0)
                    throw new ArgumentOutOfRangeException(nameof(value), "Must be non-negative.");
                _maxBytes = value;
            }
        }

#pragma warning disable CS0618 // reads the obsolete flag only to reject a meaningless combination
        internal bool HasVerifyFlagWithoutExpectedHash =>
            VerifyChecksum &&
            string.IsNullOrEmpty(ExpectedMd5) &&
            string.IsNullOrEmpty(ExpectedSha256);
#pragma warning restore CS0618
    }

    /// <summary>
    /// Result of a file download operation.
    /// </summary>
    public class DownloadResult
    {
        /// <summary>Full (canonicalized) path of the downloaded file.</summary>
        public string FilePath { get; set; }

        /// <summary>Size of the downloaded file in bytes, including a resumed partial.</summary>
        public long FileSize { get; set; }

        /// <summary>
        /// Duration of the download, from the start of the call to the commit of the file, measured
        /// with a monotonic clock (<see cref="System.Diagnostics.Stopwatch"/>).
        /// </summary>
        public TimeSpan ElapsedTime { get; set; }

        /// <summary>
        /// <c>true</c> when an existing <c>.part</c> file was continued with a range request;
        /// <c>false</c> when the file was downloaded from the start.
        /// </summary>
        public bool WasResumed { get; set; }
    }

    /// <summary>
    /// Thrown when a downloaded file's checksum does not match the expected value. It is a
    /// <see cref="UHttpChecksumException"/>, the type the Unity download helpers throw for the same
    /// failure, and so a <see cref="UHttpException"/> with <see cref="UHttpErrorType.Unknown"/> (not
    /// retryable): the partial file has already been deleted and the destination is untouched.
    /// </summary>
    public class ChecksumMismatchException : UHttpChecksumException
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="ChecksumMismatchException"/> class.
        /// </summary>
        public ChecksumMismatchException(string algorithm, string expected, string actual)
            : base(algorithm, expected, actual)
        {
        }
    }

    /// <summary>
    /// File downloader with resume support, progress tracking, and checksum verification.
    /// <para><b>Memory Note:</b> Response bodies are streamed directly to disk using a pooled
    /// transfer buffer. Large downloads no longer require the full payload to be buffered in
    /// managed memory.</para>
    /// <para><b>Security Note:</b> If <c>destinationPath</c> is constructed from untrusted
    /// input (e.g., server-provided filenames), use <see cref="BasePath"/> to restrict writes
    /// to a specific directory. Without <c>BasePath</c>, the caller is responsible for
    /// validating the destination path.</para>
    /// </summary>
    public class FileDownloader
    {
        private const int DownloadBufferSize = StreamingFileWriter.TransferBufferSize;
        private const int MaxValidatorLength = 1024;

        // The sidecar is "<validator>\n<SHA-256 hex of the request URL>" (#1027), or with a resume key
        // "<validator>\nkey:<SHA-256 hex of the key>" (#1498): room for both lines.
        private const int MaxValidatorRecordLength = MaxValidatorLength + 128;

        // Shortest time between two progress reports of a running body (100 ms), in Stopwatch ticks (#1023).
        private static readonly long ProgressIntervalTicks = Stopwatch.Frequency / 10;

        /// <summary>Suffix of the in-progress file written next to the destination.</summary>
        internal const string PartFileSuffix = ".part";

        /// <summary>
        /// Marks a sidecar bound to <see cref="DownloadOptions.ResumeKey"/>, so that a key equal to
        /// a URL never matches a sidecar bound to that URL, and the other way round (#1498).
        /// </summary>
        private const string ResumeKeyRecordPrefix = "key:";

        /// <summary>Suffix of the sidecar holding the partial's strong validator (sent as If-Range).</summary>
        internal const string ValidatorFileSuffix = ".part.validator";

        /// <summary>
        /// Longest path Windows opens for a runtime without long path support: MAX_PATH (260)
        /// counts the terminating null character.
        /// </summary>
        private const int WindowsMaxPathLength = 259;

        // File.WriteAllText's encoding: UTF-8 without a byte order mark.
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        private readonly UHttpClient _client;

        /// <summary>
        /// Case-insensitive only on Windows and macOS desktop, whose default volumes are
        /// case-insensitive. Mono and IL2CPP report <see cref="OSPlatform.OSX"/> on iOS, tvOS and
        /// visionOS too, where the data volume is case-sensitive, so those players compare ordinally
        /// (#1020). Ordinal never accepts a path outside the base; it can only reject a differently
        /// cased spelling of an inside path.
        /// </summary>
        internal static readonly StringComparison PathComparison =
#if (UNITY_IOS || UNITY_TVOS || UNITY_VISIONOS) && !UNITY_EDITOR
            StringComparison.Ordinal;
#else
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
#endif

        // Destinations, partials and sidecars of the downloads running in this process (#1025).
        // Declared after PathComparison, which its comparer reads during static initialization.
        private static readonly object InFlightLock = new object();
        private static readonly HashSet<string> InFlightPaths = new HashSet<string>(
            PathComparison == StringComparison.OrdinalIgnoreCase
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal);

        /// <summary>
        /// Optional base directory to restrict file writes. When set, all destination paths
        /// are validated to be within this directory after canonicalization, and no existing
        /// path component below it (directory, destination, <c>.part</c> or validator sidecar) may
        /// be a symbolic link, junction or other reparse point, because the file system would
        /// follow it outside the base. The base directory itself may contain links.
        /// Prevents path traversal attacks when paths are constructed from untrusted input.
        /// <para>The value is read once when <see cref="DownloadFileAsync"/> starts. The check
        /// runs before the request and again right after the <c>.part</c> file is opened, before
        /// any byte is written. A new partial and its sidecar are created with an exclusive create
        /// (it fails instead of following a link planted at their path), and the commit renames
        /// the partial onto the destination (on POSIX a rename replaces a link there instead of
        /// writing through it). A residual
        /// race remains, because netstandard2.1 has no no-follow or directory-relative open: a
        /// directory below the base swapped for a link after the first check is followed by the
        /// file operations before the second check (creating the destination directory, deleting
        /// the old <c>.part</c> and validator sidecar, and creating the empty <c>.part</c>), and one
        /// swapped after the second check by every later file operation; the second check stops only the body writes and the commit. A resumed
        /// <c>.part</c> swapped for a link and back around the open is also followed. Code that can change the base directory concurrently with a download can
        /// therefore redirect it; keep the base in storage only the application writes.</para>
        /// </summary>
        public string BasePath { get; set; }

        /// <summary>
        /// The flush-to-disk and commit steps; replaced only by tests, to observe their order (#1024).
        /// </summary>
        internal IPartFileOperations PartFileOperations { get; set; } = DefaultPartFileOperations.Instance;

        /// <summary>
        /// Test seam: the monotonic clock, in <see cref="Stopwatch"/> ticks, that spaces progress reports (#1023).
        /// </summary>
        internal Func<long> MonotonicTimestampProvider { get; set; } = Stopwatch.GetTimestamp;

        /// <summary>
        /// Reads the attributes that tell whether this runtime opens a path over
        /// <see cref="WindowsMaxPathLength"/>; <c>null</c> where that limit does not exist (every
        /// platform but Windows), so nothing is probed. Replaced only by tests (#1497).
        /// </summary>
        internal Func<string, FileAttributes> LongPathAttributesReader { get; set; } =
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? File.GetAttributes : (Func<string, FileAttributes>)null;

        /// <summary>
        /// Creates a downloader that sends its requests through <paramref name="client"/> (its
        /// interceptors, timeouts and transport apply). The client is not owned or disposed.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="client"/> is null.</exception>
        public FileDownloader(UHttpClient client)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
        }

        /// <summary>
        /// Download a file to the specified path.
        /// <para>Bytes are written to <c>destinationPath + ".part"</c>; the destination is only
        /// created (or atomically replaced) after the body completed and any checksum matched, so a
        /// failed, cancelled or corrupt download never leaves a truncated file at the destination
        /// and never touches an existing complete file there.</para>
        /// <para>With <see cref="DownloadOptions.EnableResume"/>, the strong validator of the
        /// response (strong <c>ETag</c>, or a strong <c>Last-Modified</c>) and a hash of
        /// <paramref name="url"/> (or of <see cref="DownloadOptions.ResumeKey"/> when it is set) are
        /// kept in <c>destinationPath + ".part.validator"</c>, and a later call with the same URL (or
        /// the same key) resumes the partial with <c>Range</c> + <c>If-Range</c> and
        /// <c>Accept-Encoding: identity</c>. A changed resource (200), a 416, or a 206 whose
        /// <c>Content-Range</c> does not continue the partial or that does not repeat the stored
        /// validator restarts the download from scratch. Error responses (4xx/5xx) throw and leave
        /// every file untouched; any other failure of a resumed transfer except cancellation and
        /// timeout discards the partial. Partials without a strong validator, or recorded for
        /// another URL or key, are not resumed; a validator that cannot be written only disables
        /// resume.
        /// Resumable downloads are not transparently decoded by a decompression interceptor: a
        /// server that sends a content-coded body despite <c>Accept-Encoding: identity</c> has its
        /// bytes saved as sent.</para>
        /// <para>Only one download at a time may use a destination in this process: while one runs,
        /// another call whose destination, <c>.part</c> or validator path is one of its paths
        /// (compared like <see cref="BasePath"/>: case-insensitively on Windows and macOS desktop)
        /// throws <see cref="IOException"/> before it sends a request or touches a file, and the
        /// running download is unaffected. Paths are compared after
        /// <see cref="Path.GetFullPath(string)"/>, so two spellings of one file through a symbolic
        /// link or a hard link are not recognized as the same destination. The exclusion does not
        /// span processes: another process writing the same destination (an app extension, a second
        /// player instance) is not detected.</para>
        /// <para>On Windows the <c>.part</c> path (5 characters longer than the destination) must fit
        /// the path limit of the runtime. Where the runtime has no long path support that limit is 259
        /// characters, so the full destination path can have at most 254; a longer one throws
        /// <see cref="PathTooLongException"/> before the request is sent.</para>
        /// </summary>
        /// <exception cref="IOException">
        /// Another download in this process is using <paramref name="destinationPath"/> or one of
        /// its sidecar paths; nothing was sent or written. Also thrown for file-system failures.
        /// </exception>
        /// <exception cref="PathTooLongException">
        /// On Windows, <c>destinationPath + ".part"</c> is longer than the paths this runtime can open;
        /// nothing was sent or written.
        /// </exception>
        /// <exception cref="UHttpException">
        /// HTTP request failed, or the file would exceed <see cref="DownloadOptions.MaxBytes"/>
        /// (the partial is deleted).
        /// </exception>
        /// <exception cref="ChecksumMismatchException">
        /// <see cref="DownloadOptions.ExpectedSha256"/> or <see cref="DownloadOptions.ExpectedMd5"/>
        /// is set and the downloaded bytes do not match; the partial is deleted.
        /// </exception>
        /// <exception cref="ArgumentException">
        /// The obsolete <c>VerifyChecksum</c> flag is set without an expected hash, or
        /// <paramref name="destinationPath"/> escapes <see cref="BasePath"/> (lexically, or through
        /// a symbolic link or reparse point below it).
        /// </exception>
        public async Task<DownloadResult> DownloadFileAsync(
            string url,
            string destinationPath,
            DownloadOptions options = null,
            CancellationToken cancellationToken = default)
        {
            if (url == null) throw new ArgumentNullException(nameof(url));
            if (destinationPath == null) throw new ArgumentNullException(nameof(destinationPath));
            if (options == null) options = new DownloadOptions();
            if (options.HasVerifyFlagWithoutExpectedHash)
            {
                // Fail closed: the caller asked for verification but gave nothing to verify against.
                throw new ArgumentException(
                    "VerifyChecksum is set but neither ExpectedSha256 nor ExpectedMd5 is; " +
                    "set an expected hash (it enables verification by itself) or clear the flag.",
                    nameof(options));
            }

            // Path traversal protection: canonicalize and validate against BasePath
            destinationPath = Path.GetFullPath(destinationPath);

            // Every option is read here, once (#1019): a caller or progress callback that changes
            // the options while the body streams cannot change this download's resume, progress,
            // checksum or size rules.
            var session = new DownloadSession(
                url,
                destinationPath,
                options,
                BasePath,
                PartFileOperations ?? DefaultPartFileOperations.Instance,
                MonotonicTimestampProvider ?? Stopwatch.GetTimestamp);
            if (session.BasePath != null)
                EnsureWithinBasePath(session);
            EnsurePartPathFits(session.PartPath, LongPathAttributesReader);

            // Before the first read of the partial: a second call for these paths fails here and
            // never reads, truncates or deletes the files of the call that holds them (#1025).
            AcquireDestination(session);
            try
            {
                // Monotonic: a wall-clock adjustment cannot make the elapsed time jump or go negative.
                var timer = Stopwatch.StartNew();
                FindResumablePartial(session);

                UHttpStreamingResponse response = await NegotiateResponseAsync(session, cancellationToken)
                    .ConfigureAwait(false);
                DownloadResult result;
                try
                {
                    PrepareDestination(session, response, out long totalSize, out long expectedCompleteLength);
                    await WritePartFileAsync(
                            session,
                            response,
                            totalSize,
                            expectedCompleteLength,
                            timer,
                            cancellationToken)
                        .ConfigureAwait(false);
                    result = CommitDownload(session, timer);
                }
                finally
                {
                    await response.DisposeAsync().ConfigureAwait(false);
                }

                // Last: nothing after it can fail, so only a successful download reports completion (#1023).
                ReportCompletion(session, result);
                return result;
            }
            finally
            {
                ReleaseDestination(session);
            }
        }

        /// <summary>
        /// Refuses, before the request, a <c>.part</c> path this runtime cannot open: Windows Mono and
        /// IL2CPP report such a path as a missing directory only when the body is written (#1497).
        /// The validator sidecar is not checked: its write is best-effort.
        /// </summary>
        private static void EnsurePartPathFits(string partPath, Func<string, FileAttributes> readAttributes)
        {
            if (readAttributes == null ||
                partPath.Length <= WindowsMaxPathLength ||
                CanOpenLongPath(partPath, readAttributes))
            {
                return;
            }

            throw new PathTooLongException(
                "The temporary file path of this download is " +
                partPath.Length.ToString(CultureInfo.InvariantCulture) + " characters long, over the " +
                WindowsMaxPathLength.ToString(CultureInfo.InvariantCulture) +
                "-character limit of paths this runtime can open on Windows. Use a destination path of at most " +
                (WindowsMaxPathLength - PartFileSuffix.Length).ToString(CultureInfo.InvariantCulture) +
                " characters (\"" + PartFileSuffix + "\" is added to it): " + partPath);
        }

        /// <summary>
        /// Asks the runtime whether it opens a path over <see cref="WindowsMaxPathLength"/> (CoreCLR
        /// does, and a process with Windows long paths enabled) instead of assuming it from the length.
        /// Windows reports a path over the limit as "path not found", like a missing directory, so the
        /// probe is a file directly in a directory that exists: the path itself, or, when its
        /// directory is still to be created, a long name in the nearest existing one.
        /// </summary>
        internal static bool CanOpenLongPath(string path, Func<string, FileAttributes> readAttributes)
        {
            string directory = Path.GetDirectoryName(path);
            string existing = directory;
            while (!string.IsNullOrEmpty(existing) && !IsExistingDirectory(existing, readAttributes))
                existing = Path.GetDirectoryName(existing);

            // No reachable ancestor (a missing drive): not a length problem, the write reports it.
            if (string.IsNullOrEmpty(existing))
                return true;

            string probe = path;
            if (existing.Length != directory.Length)
            {
                probe = EnsureTrailingDirectorySeparator(existing);
                probe = probe.PadRight(Math.Max(WindowsMaxPathLength, probe.Length) + 1, 'p');
            }

            try
            {
                readAttributes(probe);
                return true;
            }
            catch (DirectoryNotFoundException)
            {
                return false;
            }
            catch (PathTooLongException)
            {
                return false;
            }
            catch (IOException)
            {
                // The file system answered for the long path (usually FileNotFoundException).
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                return true;
            }
        }

        private static bool IsExistingDirectory(string path, Func<string, FileAttributes> readAttributes)
        {
            try
            {
                return (readAttributes(path) & FileAttributes.Directory) != 0;
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <summary>
        /// Claims the destination, the <c>.part</c> and the validator path for this call, or throws
        /// <see cref="IOException"/> when a running download in this process holds any of them
        /// (also as one of its other two paths: a destination named like another's partial).
        /// </summary>
        private static void AcquireDestination(DownloadSession session)
        {
            lock (InFlightLock)
            {
                if (InFlightPaths.Contains(session.DestinationPath) ||
                    InFlightPaths.Contains(session.PartPath) ||
                    InFlightPaths.Contains(session.ValidatorPath))
                {
                    throw new IOException(
                        "Another download to this destination (or its .part or .part.validator file) " +
                        "is in progress in this process: " + session.DestinationPath);
                }

                InFlightPaths.Add(session.DestinationPath);
                InFlightPaths.Add(session.PartPath);
                InFlightPaths.Add(session.ValidatorPath);
            }
        }

        private static void ReleaseDestination(DownloadSession session)
        {
            lock (InFlightLock)
            {
                InFlightPaths.Remove(session.DestinationPath);
                InFlightPaths.Remove(session.PartPath);
                InFlightPaths.Remove(session.ValidatorPath);
            }
        }

        /// <summary>
        /// Resume only a partial file whose strong validator was recorded when it was started
        /// (RFC 9110 section 13.1.5: If-Range needs a strong validator). The destination path
        /// itself always holds a complete file and is never appended to.
        /// </summary>
        private static void FindResumablePartial(DownloadSession session)
        {
            if (!session.EnableResume || !File.Exists(session.PartPath))
                return;

            // Only a partial started for this same URL (#1027), or this same resume key (#1498), is resumed.
            string ifRange = TryReadValidator(session.ValidatorPath, session.Url, session.ResumeKey);
            long existingSize = 0;
            if (ifRange != null)
                existingSize = new FileInfo(session.PartPath).Length;
            if (existingSize <= 0)
            {
                existingSize = 0;
                ifRange = null;
            }

            session.ExistingSize = existingSize;
            session.IfRange = ifRange;
        }

        /// <summary>
        /// Sends the (range) request and settles whether the partial is continued: a restart, a
        /// non-success status or an unsolicited 206 is handled here. Returns the response whose body
        /// is written, owned by the caller; on an exception no response is left open.
        /// </summary>
        private async Task<UHttpStreamingResponse> NegotiateResponseAsync(
            DownloadSession session,
            CancellationToken cancellationToken)
        {
            UHttpStreamingResponse response = await SendDownloadRequestAsync(
                    session.Url,
                    session.ExistingSize,
                    session.IfRange,
                    session.EnableResume,
                    cancellationToken)
                .ConfigureAwait(false);
            try
            {
                if (session.ExistingSize > 0)
                {
                    // 416: the partial no longer fits the representation. A 206 whose Content-Range
                    // does not continue exactly where the partial ends cannot be appended (RFC 9110
                    // section 14.4). Both mean the partial is unusable: discard it and start over.
                    bool restart = (int)response.StatusCode == 416 ||
                                   (response.StatusCode == HttpStatusCode.PartialContent &&
                                    !IsResumableContinuation(response.Headers, session.ExistingSize, session.IfRange));
                    if (restart)
                    {
                        session.ExistingSize = 0;
                        DeletePartFiles(session.PartPath, session.ValidatorPath);

                        var discarded = response;
                        response = null;
                        await discarded.DisposeAsync().ConfigureAwait(false);
                        response = await SendDownloadRequestAsync(
                                session.Url,
                                0,
                                null,
                                session.EnableResume,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                }

                // Errors throw before any file is touched: the partial and any complete file at
                // the destination survive a 4xx/5xx (or a 416 on a non-range request).
                ThrowIfNotSuccessful(response);

                if (response.StatusCode == HttpStatusCode.PartialContent && session.ExistingSize == 0)
                {
                    // 206 is only valid as an answer to a Range request (RFC 9110 section 15.3.7).
                    throw new UHttpException(new UHttpError(
                        UHttpErrorType.HttpError,
                        "Server sent 206 Partial Content to a request without Range.",
                        statusCode: response.StatusCode));
                }

                // Any other 2xx on a resume attempt (200 when the server ignored Range or the
                // If-Range validator no longer matches) carries the full representation: restart.
                if (response.StatusCode != HttpStatusCode.PartialContent)
                    session.ExistingSize = 0;

                return response;
            }
            catch
            {
                if (response != null)
                    await response.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>
        /// Reads the announced sizes, refuses a representation larger than
        /// <see cref="DownloadOptions.MaxBytes"/> before anything is written, and prepares the
        /// destination directory and the validator sidecar for the body.
        /// </summary>
        private static void PrepareDestination(
            DownloadSession session,
            UHttpStreamingResponse response,
            out long totalSize,
            out long expectedCompleteLength)
        {
            long existingSize = session.ExistingSize;
            long maxBytes = session.MaxBytes;

            // A resumed 206 must end with exactly the complete length it announced.
            expectedCompleteLength = -1;
            if (existingSize > 0)
            {
                TryParseContentRange(
                    response.Headers.Get("Content-Range"),
                    out _,
                    out _,
                    out expectedCompleteLength);
            }

            // Determine total size from Content-Length: 1*DIGIT (RFC 9110 section 8.6), so no sign,
            // whitespace or culture-specific form is accepted; anything else counts as absent.
            totalSize = 0;
            long contentLength = -1;
            var contentLengthHeader = response.Headers.Get("Content-Length");
            if (!string.IsNullOrEmpty(contentLengthHeader) &&
                long.TryParse(contentLengthHeader, NumberStyles.None, CultureInfo.InvariantCulture, out var cl))
            {
                contentLength = cl;
                totalSize = existingSize + cl;
            }

            // A representation announced larger than MaxBytes is refused before any file is
            // touched; the resumed partial counts toward the limit and is discarded with it.
            // Written as subtractions so a hostile Content-Length cannot overflow the check.
            if (maxBytes > 0 &&
                (existingSize > maxBytes ||
                 contentLength > maxBytes - existingSize ||
                 expectedCompleteLength > maxBytes))
            {
                DeletePartFiles(session.PartPath, session.ValidatorPath);
                throw MaxBytesExceeded(maxBytes);
            }

            // Ensure directory exists
            var dir = Path.GetDirectoryName(session.DestinationPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            if (existingSize == 0)
            {
                // Unpair the old partial from its validator before anything else: if the
                // truncating open below fails (file locked, no permission) or the process dies,
                // the old bytes are left without a validator and are never resumed.
                DeleteFileIfExists(session.ValidatorPath);
            }
        }

        /// <summary>
        /// Streams the body into the <c>.part</c> file, checks a resumed 206 filled its announced
        /// length and verifies the expected hashes. Every failure leaves the partial in the state
        /// the resume rules require (kept, or deleted with its sidecar).
        /// </summary>
        private static async Task WritePartFileAsync(
            DownloadSession session,
            UHttpStreamingResponse response,
            long totalSize,
            long expectedCompleteLength,
            Stopwatch timer,
            CancellationToken cancellationToken)
        {
            bool bodyComplete = false;
            try
            {
                using (var hashState = CreateHashState(session))
                {
                    if (hashState.IsEnabled && session.ExistingSize > 0)
                    {
                        await SeedHashStateFromExistingFileAsync(
                                session.PartPath,
                                hashState,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }

                    await CopyBodyToPartFileAsync(
                            session,
                            response,
                            hashState,
                            totalSize,
                            timer,
                            cancellationToken)
                        .ConfigureAwait(false);

                    if (expectedCompleteLength >= 0 &&
                        new FileInfo(session.PartPath).Length != expectedCompleteLength)
                    {
                        // The 206 body did not fill the representation its Content-Range
                        // described: the partial cannot be trusted or committed.
                        DeletePartFiles(session.PartPath, session.ValidatorPath);
                        throw new UHttpException(new UHttpError(
                            UHttpErrorType.HttpError,
                            "Partial Content body length does not match its Content-Range.",
                            statusCode: response.StatusCode));
                    }

                    bodyComplete = true;
                    try
                    {
                        VerifyHashes(session, hashState);
                    }
                    catch (ChecksumMismatchException)
                    {
                        // Corrupt bytes must not be resumed from or appended to later.
                        DeletePartFiles(session.PartPath, session.ValidatorPath);
                        throw;
                    }
                }
            }
            catch (Exception ex) when (session.ExistingSize > 0 && !bodyComplete && !session.PathsRedirected &&
                                       !IsCancellation(ex, cancellationToken))
            {
                // A resumed attempt that fails for any reason other than cancellation (a body
                // that cannot be decoded or read, a disk error) may fail the same way on every
                // later attempt: discard the partial so the next call starts over (#1026).
                // The file stream is closed here.
                TryDeleteFile(session.PartPath);
                TryDeleteFile(session.ValidatorPath);
                throw;
            }
            finally
            {
                // Without resume an interrupted partial has no further use; an oversized one
                // must not keep occupying storage either. The file stream is closed here.
                if (!bodyComplete && !session.PathsRedirected &&
                    (!session.EnableResume || session.MaxBytesExceeded))
                    DeletePartFiles(session.PartPath, session.ValidatorPath);
            }
        }

        /// <summary>
        /// Streams the body through <see cref="StreamingFileWriter"/>: appends to (resume) or replaces the
        /// <c>.part</c> file, records the validator of a new representation first, and stops before a
        /// write would pass <see cref="DownloadOptions.MaxBytes"/>. The file stream is closed when this
        /// returns.
        /// </summary>
        private static async Task CopyBodyToPartFileAsync(
            DownloadSession session,
            UHttpStreamingResponse response,
            DownloadHashState hashState,
            long totalSize,
            Stopwatch timer,
            CancellationToken cancellationToken)
        {
            long existingSize = session.ExistingSize;
            FileMode fileMode;
            if (existingSize > 0)
            {
                // The resumed partial must already exist: FileMode.Open never creates, so a
                // dangling link planted at the .part path since the first check fails the open
                // instead of creating its target outside BasePath (#1497). Appending starts at
                // the end (seek below), as FileMode.Append would.
                fileMode = FileMode.Open;
            }
            else
            {
                // A new partial is created exclusively (O_CREAT | O_EXCL, CREATE_NEW) after the old
                // one is unlinked: the open never truncates or writes through a symbolic link
                // planted at the .part path, it fails instead (#1497). Deleting a link removes the
                // link, not its target; the directory exists (PrepareDestination).
                File.Delete(session.PartPath);
                fileMode = FileMode.CreateNew;
            }

            using (var fileStream = new FileStream(
                session.PartPath,
                fileMode,
                FileAccess.Write,
                FileShare.None,
                DownloadBufferSize,
                FileOptions.Asynchronous))
            {
                // Again after the open and before the first write (#1497): a directory or a
                // resumed partial replaced by a link since the first check is refused with
                // nothing written through it, and no cleanup deletes through the link.
                if (session.BasePath != null)
                {
                    try
                    {
                        EnsureWithinBasePath(session);
                    }
                    catch (ArgumentException)
                    {
                        session.PathsRedirected = true;
                        throw;
                    }
                }

                if (existingSize > 0)
                    fileStream.Seek(0, SeekOrigin.End);

                if (existingSize == 0)
                {
                    // The partial is now truncated and belongs to the new
                    // representation: record its strong validator and URL (or resume
                    // key) before writing its bytes, so an interrupted download
                    // resumes only against the same representation of the same URL
                    // (or key). No strong validator, or a sidecar that cannot be
                    // written: not resumed.
                    WriteValidatorBestEffort(
                        session.ValidatorPath,
                        session.EnableResume ? SelectStrongValidator(response.Headers) : null,
                        session.Url,
                        session.ResumeKey);
                }

                await StreamingFileWriter.CopyAsync(
                        response.Body,
                        fileStream,
                        new PartFileCopyObserver(session, hashState, totalSize, timer),
                        cancellationToken)
                    .ConfigureAwait(false);

                // Stable storage before the commit rename (#1024): see DownloadOptions.FlushToDisk.
                if (session.FlushToDisk)
                    session.PartFileOperations.FlushToDisk(fileStream);
            }
        }

        /// <summary>
        /// Moves the complete, verified partial to the destination and removes its sidecar.
        /// </summary>
        private static DownloadResult CommitDownload(DownloadSession session, Stopwatch timer)
        {
            // The destination only ever receives a complete, verified file.
            session.PartFileOperations.Commit(session.PartPath, session.DestinationPath);

            // The download succeeded: a sidecar left behind has no partial to resume.
            TryDeleteFile(session.ValidatorPath);

            return new DownloadResult
            {
                FilePath = session.DestinationPath,
                FileSize = new FileInfo(session.DestinationPath).Length,
                ElapsedTime = timer.Elapsed,
                WasResumed = session.ExistingSize > 0
            };
        }

        private async Task<UHttpStreamingResponse> SendDownloadRequestAsync(
            string url,
            long rangeStart,
            string ifRange,
            bool enableResume,
            CancellationToken cancellationToken)
        {
            var request = _client.Get(url);
            if (enableResume)
            {
                // Byte offsets are only meaningful against one fixed coding of the representation,
                // and a content-coded range cannot be decoded on its own: keep downloads identity.
                request.WithHeader("Accept-Encoding", "identity");

                // A server may send a coded body anyway (objects stored with Content-Encoding).
                // Opt out of transparent decoding so the partial holds the representation's wire
                // bytes and a Range offset refers to the same bytes (RFC 9110 section 14.2, #1026).
                request.WithMetadata(RequestMetadataKeys.DisableTransparentDecompression, true);
            }

            if (rangeStart > 0)
            {
                request.WithHeader("Range", "bytes=" + rangeStart.ToString(CultureInfo.InvariantCulture) + "-");
                if (ifRange != null)
                    request.WithHeader("If-Range", ifRange);
            }

            return await request.SendStreamingAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// True when a 206 response continues the partial file exactly up to the end of the
        /// representation: a single <c>Content-Range: bytes first-last/complete</c> with a known
        /// complete length, whose first byte equals the partial's length and whose last byte is
        /// the representation's last byte (RFC 9110 section 14.4), and that repeats the stored
        /// strong validator: the same entity-tag, or for a date validator the same
        /// <c>Last-Modified</c>. Parts combine only when they share the same strong validator
        /// (RFC 9110 section 15.3.7.3), so a 206 without it is not appended even when the server
        /// should have honoured <c>If-Range</c> (#1027).
        /// </summary>
        private static bool IsResumableContinuation(HttpHeaders headers, long existingSize, string storedValidator)
        {
            var contentRange = headers.Get("Content-Range");
            if (contentRange == null ||
                !TryParseContentRange(contentRange, out var first, out var last, out var completeLength) ||
                first != existingSize ||
                completeLength < 0 ||
                last != completeLength - 1)
            {
                return false;
            }

            if (string.IsNullOrEmpty(storedValidator))
                return false;

            if (storedValidator[0] == '"')
            {
                // Strong comparison (RFC 9110 section 8.8.3.2): a weak or missing tag never matches.
                var etag = headers.Get("ETag");
                return etag != null && string.Equals(etag.Trim(), storedValidator, StringComparison.Ordinal);
            }

            var lastModified = headers.Get("Last-Modified");
            return lastModified != null &&
                   TryParseHttpDate(lastModified.Trim(), out var responseDate) &&
                   TryParseHttpDate(storedValidator, out var storedDate) &&
                   responseDate == storedDate;
        }

        /// <summary>
        /// Parses <c>bytes first-last/complete-length</c> or <c>bytes first-last/*</c>
        /// (RFC 9110 section 14.4). Returns false for any other unit or shape.
        /// <paramref name="completeLength"/> is -1 when the complete length is unknown (<c>*</c>).
        /// </summary>
        internal static bool TryParseContentRange(
            string contentRange,
            out long first,
            out long last,
            out long completeLength)
        {
            first = -1;
            last = -1;
            completeLength = -1;
            if (contentRange == null)
                return false;

            var value = contentRange.Trim();
            const string unit = "bytes ";
            if (!value.StartsWith(unit, StringComparison.OrdinalIgnoreCase))
                return false;

            var dashIndex = value.IndexOf('-', unit.Length);
            var slashIndex = dashIndex < 0 ? -1 : value.IndexOf('/', dashIndex + 1);
            if (dashIndex < 0 || slashIndex < 0)
                return false;

            if (!long.TryParse(
                    value.Substring(unit.Length, dashIndex - unit.Length),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out first) ||
                !long.TryParse(
                    value.Substring(dashIndex + 1, slashIndex - dashIndex - 1),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out last) ||
                last < first)
            {
                first = -1;
                last = -1;
                return false;
            }

            var complete = value.Substring(slashIndex + 1);
            if (complete == "*")
                return true;

            if (long.TryParse(complete, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedComplete) &&
                parsedComplete > last)
            {
                completeLength = parsedComplete;
                return true;
            }

            first = -1;
            last = -1;
            return false;
        }

        /// <summary>
        /// Picks a strong validator usable in <c>If-Range</c> (RFC 9110 sections 8.8.1, 8.8.2.2
        /// and 13.1.5): a strong <c>ETag</c>, else a <c>Last-Modified</c> at least one second
        /// before the response <c>Date</c>. Weak entity-tags are never used.
        /// </summary>
        internal static string SelectStrongValidator(HttpHeaders headers)
        {
            var etag = headers.Get("ETag");
            if (etag != null)
            {
                etag = etag.Trim();
                if (etag.Length >= 2 && etag[0] == '"' && etag[etag.Length - 1] == '"' && IsSafeValidator(etag))
                    return etag;

                // A weak or malformed entity-tag: fall through to Last-Modified only when no
                // entity-tag was sent at all (RFC 9110 section 13.1.5 prefers the entity-tag).
                return null;
            }

            var lastModified = headers.Get("Last-Modified");
            var date = headers.Get("Date");
            if (lastModified == null || date == null)
                return null;

            lastModified = lastModified.Trim();
            if (!TryParseHttpDate(lastModified, out var lastModifiedAt) ||
                !TryParseHttpDate(date.Trim(), out var dateAt) ||
                lastModifiedAt > dateAt.AddSeconds(-1) ||
                !IsSafeValidator(lastModified))
            {
                return null;
            }

            // The validator is sent back as If-Range, and a sender MUST generate an HTTP-date as
            // IMF-fixdate (RFC 9110 Section 5.6.7): an IMF-fixdate (the only format with a comma
            // after the three-letter day name) is echoed as received, an obsolete format is rewritten.
            return lastModified[3] == ','
                ? lastModified
                : lastModifiedAt.UtcDateTime.ToString("r", CultureInfo.InvariantCulture);
        }

        // RFC 9110 Section 5.6.7 HTTP-date: IMF-fixdate and the two obsolete formats (the shared Core
        // parser, #460).
        private static bool TryParseHttpDate(string value, out DateTimeOffset result)
        {
            return HttpDate.TryParse(value, out result);
        }

        private static bool IsSafeValidator(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > MaxValidatorLength)
                return false;

            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c < 0x20 || c > 0x7E)
                    return false;
            }

            return true;
        }

        /// <summary>
        /// The validator sidecar's content: the strong validator, a line feed, and the lowercase
        /// hex SHA-256 of the request URL the partial was started for (#1027). With a
        /// <paramref name="resumeKey"/>, the prefix <c>key:</c> and the hash of the key replace the
        /// hash of the URL (#1498). Neither the URL nor the key is stored, so a signed query string
        /// never reaches the disk.
        /// </summary>
        internal static string CreateValidatorRecord(string validator, string url, string resumeKey = null)
        {
            return validator + "\n" + CreateBinding(url, resumeKey);
        }

        /// <summary>
        /// The sidecar's second line: what the partial is bound to. An empty key counts as not set.
        /// </summary>
        private static string CreateBinding(string url, string resumeKey)
        {
            return string.IsNullOrEmpty(resumeKey)
                ? HashText(url)
                : ResumeKeyRecordPrefix + HashText(resumeKey);
        }

        private static string HashText(string text)
        {
            // IncrementalHash, like the checksum path: no CryptoConfig name lookup for stripping to break.
            using (var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                sha256.AppendData(Encoding.UTF8.GetBytes(text));
                return ToHexLower(sha256.GetHashAndReset());
            }
        }

        private static string ToHexLower(byte[] hash)
        {
            return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
        }

        /// <summary>
        /// Reads the strong validator recorded for <paramref name="resumeKey"/>, or for
        /// <paramref name="url"/> when no key is set; null when the sidecar is missing, unreadable,
        /// malformed, from an older format without a URL, or recorded for another URL or key. Any
        /// null means the partial is not resumed.
        /// </summary>
        private static string TryReadValidator(string validatorPath, string url, string resumeKey)
        {
            try
            {
                var info = new FileInfo(validatorPath);
                if (!info.Exists || info.Length == 0 || info.Length > MaxValidatorRecordLength)
                    return null;

                var record = File.ReadAllText(validatorPath);
                int newline = record.IndexOf('\n');
                if (newline <= 0 ||
                    !string.Equals(
                        record.Substring(newline + 1),
                        CreateBinding(url, resumeKey),
                        StringComparison.Ordinal))
                {
                    return null;
                }

                var value = record.Substring(0, newline);
                if (!IsSafeValidator(value))
                    return null;

                bool isEntityTag = value.Length >= 2 && value[0] == '"' && value[value.Length - 1] == '"';
                return isEntityTag || TryParseHttpDate(value, out _) ? value : null;
            }
            catch (IOException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>
        /// Records the partial's validator; the sidecar only enables resume, so a failed write
        /// (a path over the platform limit, a directory or a read-only entry in the way, a full
        /// disk) leaves no sidecar behind and the download continues without resume (#1021).
        /// </summary>
        private static void WriteValidatorBestEffort(
            string validatorPath,
            string validator,
            string url,
            string resumeKey)
        {
            if (validator == null)
            {
                DeleteFileIfExists(validatorPath);
                return;
            }

            try
            {
                // Exclusive create after the unlink, like the partial (#1497): a link planted at
                // the sidecar path fails the write instead of truncating its target.
                File.Delete(validatorPath);
                byte[] record = Utf8NoBom.GetBytes(CreateValidatorRecord(validator, url, resumeKey));
                using (var stream = new FileStream(validatorPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    stream.Write(record, 0, record.Length);
            }
            catch (IOException)
            {
                // Includes PathTooLongException and DirectoryNotFoundException. A half-written
                // record fails the hash check on read even if this delete fails too.
                TryDeleteFile(validatorPath);
            }
            catch (UnauthorizedAccessException)
            {
                TryDeleteFile(validatorPath);
            }
        }

        /// <summary>The two steps of a commit whose order matters (#1024); a seam for tests.</summary>
        internal interface IPartFileOperations
        {
            /// <summary>Writes the open partial through the OS cache to stable storage.</summary>
            void FlushToDisk(FileStream partFile);

            /// <summary>Renames the complete partial onto the destination.</summary>
            void Commit(string partPath, string destinationPath);
        }

        internal sealed class DefaultPartFileOperations : IPartFileOperations
        {
            internal static readonly DefaultPartFileOperations Instance = new DefaultPartFileOperations();

            private DefaultPartFileOperations()
            {
            }

            public void FlushToDisk(FileStream partFile)
            {
                // Synchronous: netstandard2.1 has no asynchronous flush to disk.
                partFile.Flush(true);
            }

            public void Commit(string partPath, string destinationPath)
            {
                if (File.Exists(destinationPath))
                    File.Replace(partPath, destinationPath, null);
                else
                    File.Move(partPath, destinationPath);
            }
        }

        private static UHttpException MaxBytesExceeded(long maxBytes)
        {
            // NetworkError is the project's type for an exceeded size bound (UHttpErrorType docs,
            // UHttpClientOptions.MaxBufferedResponseBodySize).
            return new UHttpException(new UHttpError(
                UHttpErrorType.NetworkError,
                "Download exceeds DownloadOptions.MaxBytes (" +
                maxBytes.ToString(CultureInfo.InvariantCulture) +
                " bytes); the partial file was deleted."));
        }

        private static void DeletePartFiles(string partPath, string validatorPath)
        {
            DeleteFileIfExists(partPath);
            DeleteFileIfExists(validatorPath);
        }

        private static void DeleteFileIfExists(string path)
        {
            if (File.Exists(path))
                File.Delete(path);
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                DeleteFileIfExists(path);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        private static bool IsCancellation(Exception exception, CancellationToken cancellationToken)
        {
            // The request timeout and background expiry are transport cancellations too: the
            // partial is intact and resumable.
            return cancellationToken.IsCancellationRequested ||
                   exception is OperationCanceledException ||
                   (exception is UHttpException httpException &&
                    (httpException.HttpError.Type == UHttpErrorType.Timeout ||
                     httpException.HttpError.Type == UHttpErrorType.Cancelled));
        }

        /// <summary>
        /// Rejects a destination outside <paramref name="basePath"/>. <see cref="Path.GetFullPath(string)"/>
        /// is lexical, so the prefix test alone would pass a path through a symbolic link (or a
        /// Windows junction) below the base that points outside it; every existing component
        /// below the base, the destination and both sidecars must therefore not be a reparse
        /// point (#1020). The base itself is the caller's and may contain links (Android's
        /// <c>/data/user/0</c>, macOS <c>/var</c>). Runs before the request and again after the
        /// partial is opened; a link swapped in around the open is not caught, because
        /// netstandard2.1 has no no-follow open (#1497, documented on <see cref="BasePath"/>).
        /// </summary>
        private static void EnsureWithinBasePath(DownloadSession session)
        {
            string destinationPath = session.DestinationPath;
            string partPath = session.PartPath;
            string validatorPath = session.ValidatorPath;
            var canonicalBase = EnsureTrailingDirectorySeparator(Path.GetFullPath(session.BasePath));
            if (!destinationPath.StartsWith(canonicalBase, PathComparison))
                throw EscapesBasePath(canonicalBase, destinationPath);

            if (IsLinkOrReparsePoint(partPath) || IsLinkOrReparsePoint(validatorPath))
                throw EscapesBasePath(canonicalBase, destinationPath);

            // Strictly below the base: the base keeps its trailing separator, so a component of
            // the base itself is shorter than it.
            for (var current = destinationPath;
                 current != null && current.Length >= canonicalBase.Length;
                 current = Path.GetDirectoryName(current))
            {
                if (IsLinkOrReparsePoint(current))
                    throw EscapesBasePath(canonicalBase, destinationPath);
            }
        }

        private static bool IsLinkOrReparsePoint(string path)
        {
            try
            {
                // Mono, IL2CPP and .NET report a symbolic link (also a dangling one) as
                // ReparsePoint from lstat; Windows reports junctions and symlinks the same way.
                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
            }
            catch (FileNotFoundException)
            {
                return false;
            }
            catch (DirectoryNotFoundException)
            {
                return false;
            }
            catch (PathTooLongException)
            {
                // An unaddressable path cannot exist, so it is not a link; the write paths
                // handle the long name (the validator sidecar write is best-effort, #1021).
                return false;
            }
        }

        private static ArgumentException EscapesBasePath(string canonicalBase, string destinationPath)
        {
            return new ArgumentException(
                "Destination path escapes the allowed base directory (lexically, or through a " +
                "symbolic link or reparse point below it). " +
                $"Base: {canonicalBase}, Resolved: {destinationPath}",
                nameof(destinationPath));
        }

        private static string EnsureTrailingDirectorySeparator(string path)
        {
            if (string.IsNullOrEmpty(path))
                return path;

            if (path[path.Length - 1] == Path.DirectorySeparatorChar ||
                path[path.Length - 1] == Path.AltDirectorySeparatorChar)
                return path;

            return path + Path.DirectorySeparatorChar;
        }

        private static void ThrowIfNotSuccessful(UHttpStreamingResponse response)
        {
            if (response == null)
                throw new ArgumentNullException(nameof(response));

            if ((int)response.StatusCode >= 200 && (int)response.StatusCode < 300)
                return;

            var errorMsg = $"HTTP request failed with status {(int)response.StatusCode} {response.StatusCode}";
            throw new UHttpException(new UHttpError(
                UHttpErrorType.HttpError,
                errorMsg,
                statusCode: response.StatusCode));
        }

        /// <summary>
        /// Reports a body write, unless the previous report is less than 100 ms old or the write
        /// reached the announced size: the length and hash checks, the flush and the commit can
        /// still fail, so "all bytes" is only said by <see cref="ReportCompletion"/> (#1023).
        /// </summary>
        private static void ReportBodyProgress(
            DownloadSession session,
            long bytesDownloaded,
            long bytesTransferredThisOperation,
            long totalBytes,
            Stopwatch timer)
        {
            if (session.Progress == null || (totalBytes > 0 && bytesDownloaded >= totalBytes))
                return;

            long now = session.MonotonicTimestamp();
            if (session.LastProgressTimestamp.HasValue &&
                now - session.LastProgressTimestamp.Value < ProgressIntervalTicks)
                return;

            session.LastProgressTimestamp = now;
            Report(session.Progress, bytesDownloaded, bytesTransferredThisOperation, totalBytes, timer.Elapsed);
        }

        /// <summary>The one final report of a successful download, never throttled (#1023).</summary>
        private static void ReportCompletion(DownloadSession session, DownloadResult result)
        {
            if (session.Progress == null)
                return;

            Report(
                session.Progress,
                result.FileSize,
                result.FileSize - session.ExistingSize,
                result.FileSize,
                result.ElapsedTime);
        }

        private static void Report(
            IProgress<DownloadProgress> progress,
            long bytesDownloaded,
            long bytesTransferredThisOperation,
            long totalBytes,
            TimeSpan elapsed)
        {
            // A new object per report is the documented contract: a handler may keep it.
            progress.Report(new DownloadProgress
            {
                BytesDownloaded = bytesDownloaded,
                TotalBytes = totalBytes,
                Elapsed = elapsed,
                SpeedBytesPerSecond = elapsed.TotalSeconds > 0
                    ? bytesTransferredThisOperation / elapsed.TotalSeconds
                    : 0
            });
        }

        private static DownloadHashState CreateHashState(DownloadSession session)
        {
            // An expected hash alone enables verification (#1018); the obsolete flag plays no part.
            return new DownloadHashState(
                !string.IsNullOrEmpty(session.ExpectedMd5),
                !string.IsNullOrEmpty(session.ExpectedSha256));
        }

        private static async Task SeedHashStateFromExistingFileAsync(
            string filePath,
            DownloadHashState hashState,
            CancellationToken cancellationToken)
        {
            if (hashState == null || !hashState.IsEnabled)
                return;

            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                DownloadBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            byte[] buffer = ByteArrayPool.Rent(DownloadBufferSize);
            try
            {
                while (true)
                {
                    int bytesRead = await stream.ReadAsync(
                            buffer.AsMemory(0, buffer.Length),
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (bytesRead == 0)
                        break;

                    hashState.Append(buffer, bytesRead);
                }
            }
            finally
            {
                ByteArrayPool.Return(buffer);
            }
        }

        private static void VerifyHashes(DownloadSession session, DownloadHashState hashState)
        {
            // The expected hashes are the ones read at entry, so they always match the hash state
            // CreateHashState built from the same snapshot.
            if (!string.IsNullOrEmpty(session.ExpectedMd5))
            {
                var actualMd5 = hashState.GetMd5HexAndReset();
                if (!actualMd5.Equals(session.ExpectedMd5, StringComparison.OrdinalIgnoreCase))
                    throw new ChecksumMismatchException("MD5", session.ExpectedMd5, actualMd5);
            }

            if (!string.IsNullOrEmpty(session.ExpectedSha256))
            {
                var actualSha256 = hashState.GetSha256HexAndReset();
                if (!actualSha256.Equals(session.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                    throw new ChecksumMismatchException("SHA256", session.ExpectedSha256, actualSha256);
            }
        }

        /// <summary>
        /// One download's paths, its options as read once at entry (#1019) and the resume state the
        /// negotiation settles. Owned by a single <see cref="DownloadFileAsync"/> call, whose
        /// awaits run one after another, so it needs no synchronization.
        /// </summary>
        private sealed class DownloadSession
        {
            internal DownloadSession(
                string url,
                string destinationPath,
                DownloadOptions options,
                string basePath,
                IPartFileOperations partFileOperations,
                Func<long> monotonicTimestamp)
            {
                Url = url;
                BasePath = basePath;
                PartFileOperations = partFileOperations;
                MonotonicTimestamp = monotonicTimestamp;
                FlushToDisk = options.FlushToDisk;
                DestinationPath = destinationPath;
                PartPath = destinationPath + PartFileSuffix;
                ValidatorPath = destinationPath + ValidatorFileSuffix;
                EnableResume = options.EnableResume;
                ResumeKey = options.ResumeKey;
                Progress = options.Progress;
                ExpectedMd5 = options.ExpectedMd5;
                ExpectedSha256 = options.ExpectedSha256;
                MaxBytes = options.MaxBytes; // 0 = unlimited
            }

            internal string Url { get; }

            /// <summary><see cref="FileDownloader.BasePath"/> as read at entry, or <c>null</c>.</summary>
            internal string BasePath { get; }

            internal IPartFileOperations PartFileOperations { get; }
            internal Func<long> MonotonicTimestamp { get; }
            internal bool FlushToDisk { get; }
            internal string DestinationPath { get; }
            internal string PartPath { get; }
            internal string ValidatorPath { get; }
            internal bool EnableResume { get; }

            /// <summary><see cref="DownloadOptions.ResumeKey"/>; null or empty when unset. Never logged or stored as text.</summary>
            internal string ResumeKey { get; }

            internal IProgress<DownloadProgress> Progress { get; }
            internal string ExpectedMd5 { get; }
            internal string ExpectedSha256 { get; }
            internal long MaxBytes { get; }

            /// <summary>When the last progress report was made; <c>null</c> before the first one.</summary>
            internal long? LastProgressTimestamp { get; set; }

            /// <summary>Bytes of the partial being continued; 0 for a download from scratch.</summary>
            internal long ExistingSize { get; set; }

            /// <summary>The stored strong validator sent as <c>If-Range</c>, or <c>null</c>.</summary>
            internal string IfRange { get; set; }

            /// <summary>The body grew past <see cref="MaxBytes"/> while streaming.</summary>
            internal bool MaxBytesExceeded { get; set; }

            /// <summary>
            /// The check after the open found a link below <see cref="BasePath"/>: the paths may
            /// lead outside it, so no cleanup deletes through them (#1497).
            /// </summary>
            internal bool PathsRedirected { get; set; }
        }

        /// <summary>
        /// Applies one download's rules to each chunk of the shared copy: refuses a chunk that would pass
        /// <see cref="DownloadOptions.MaxBytes"/>, then hashes and reports the written bytes. Owned by one
        /// copy, which calls it on its own flow, so it needs no synchronization.
        /// </summary>
        private sealed class PartFileCopyObserver : IStreamingCopyObserver
        {
            private readonly DownloadSession _session;
            private readonly DownloadHashState _hashState;
            private readonly long _totalSize;
            private readonly Stopwatch _timer;
            private long _downloaded;

            internal PartFileCopyObserver(
                DownloadSession session,
                DownloadHashState hashState,
                long totalSize,
                Stopwatch timer)
            {
                _session = session;
                _hashState = hashState;
                _totalSize = totalSize;
                _timer = timer;
            }

            public void BeforeWrite(int count)
            {
                // Checked before the write, so the file never holds more
                // than MaxBytes (ExistingSize + _downloaded <= MaxBytes here).
                long maxBytes = _session.MaxBytes;
                if (maxBytes > 0 && count > maxBytes - _session.ExistingSize - _downloaded)
                {
                    _session.MaxBytesExceeded = true;
                    throw MaxBytesExceeded(maxBytes);
                }
            }

            public void AfterWrite(byte[] buffer, int count)
            {
                _downloaded += count;
                _hashState.Append(buffer, count);
                ReportBodyProgress(
                    _session,
                    _session.ExistingSize + _downloaded,
                    _downloaded,
                    _totalSize,
                    _timer);
            }
        }

        private sealed class DownloadHashState : IDisposable
        {
            private readonly IncrementalHash _md5;
            private readonly IncrementalHash _sha256;

            internal DownloadHashState(bool useMd5, bool useSha256)
            {
                if (useMd5)
                    _md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
                if (useSha256)
                    _sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            }

            internal bool IsEnabled => _md5 != null || _sha256 != null;

            internal void Append(byte[] buffer, int length)
            {
                if (buffer == null || length <= 0)
                    return;

                _md5?.AppendData(buffer, 0, length);
                _sha256?.AppendData(buffer, 0, length);
            }

            internal string GetMd5HexAndReset()
            {
                return FileDownloader.ToHexLower(_md5.GetHashAndReset());
            }

            internal string GetSha256HexAndReset()
            {
                return FileDownloader.ToHexLower(_sha256.GetHashAndReset());
            }

            public void Dispose()
            {
                _md5?.Dispose();
                _sha256?.Dispose();
            }
        }
    }
}
