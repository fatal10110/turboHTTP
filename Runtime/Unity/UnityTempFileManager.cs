#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace TurboHTTP.Unity
{
    /// <summary>
    /// Runtime policy for the Unity temp file manager.
    /// </summary>
    public sealed class UnityTempFileManagerOptions
    {
        /// <summary>
        /// Number of subdirectories the files of a session are spread over. At least 1; default 32.
        /// </summary>
        public int ShardCount { get; set; } = 32;

        /// <summary>
        /// Maximum number of paths reserved at the same time; beyond it
        /// <see cref="UnityTempFileManager.TryReservePath(string, out string)"/> returns
        /// <see langword="false"/>. Twice this number bounds the queue of deletes waiting for a retry. At least
        /// 1; default 128.
        /// </summary>
        public int MaxActiveFiles { get; set; } = 128;

        /// <summary>
        /// Maximum number of file writes and deletes that run at the same time. At least 1; default 2.
        /// </summary>
        public int MaxConcurrentIo { get; set; } = 2;

        /// <summary>
        /// How often a failed delete is retried before it is given up (a later session's startup sweep removes
        /// the file). Zero turns retries off; default 3.
        /// </summary>
        public int CleanupRetryCount { get; set; } = 3;

        /// <summary>
        /// Pause of the delete worker after a failed delete that has retries left, before it takes the next queued
        /// one. Zero for none; default 100 ms.
        /// </summary>
        public TimeSpan CleanupRetryDelay { get; set; } = TimeSpan.FromMilliseconds(100);

        /// <summary>Returns an independent copy of these options.</summary>
        public UnityTempFileManagerOptions Clone()
        {
            return new UnityTempFileManagerOptions
            {
                ShardCount = ShardCount,
                MaxActiveFiles = MaxActiveFiles,
                MaxConcurrentIo = MaxConcurrentIo,
                CleanupRetryCount = CleanupRetryCount,
                CleanupRetryDelay = CleanupRetryDelay
            };
        }

        /// <summary>
        /// Checks every value. <see cref="UnityTempFileManager.Configure"/> calls it on its own copy.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">
        /// <see cref="ShardCount"/>, <see cref="MaxActiveFiles"/> or <see cref="MaxConcurrentIo"/> is less than 1,
        /// or <see cref="CleanupRetryCount"/> or <see cref="CleanupRetryDelay"/> is negative.
        /// </exception>
        public void Validate()
        {
            if (ShardCount < 1)
                throw new ArgumentOutOfRangeException(nameof(ShardCount));
            if (MaxActiveFiles < 1)
                throw new ArgumentOutOfRangeException(nameof(MaxActiveFiles));
            if (MaxConcurrentIo < 1)
                throw new ArgumentOutOfRangeException(nameof(MaxConcurrentIo));
            if (CleanupRetryCount < 0)
                throw new ArgumentOutOfRangeException(nameof(CleanupRetryCount));
            if (CleanupRetryDelay < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(CleanupRetryDelay));
        }
    }

    /// <summary>
    /// Snapshot metrics for temp-file lifecycle behavior.
    /// </summary>
    public readonly struct UnityTempFileManagerMetrics
    {
        /// <summary>
        /// Creates a snapshot from the given values.
        /// </summary>
        /// <param name="activeFiles">Value of <see cref="ActiveFiles"/>.</param>
        /// <param name="pendingDeleteQueueDepth">Value of <see cref="PendingDeleteQueueDepth"/>.</param>
        /// <param name="created">Value of <see cref="Created"/>.</param>
        /// <param name="deleted">Value of <see cref="Deleted"/>.</param>
        /// <param name="startupSweepDeleted">Value of <see cref="StartupSweepDeleted"/>.</param>
        /// <param name="cleanupRetries">Value of <see cref="CleanupRetries"/>.</param>
        /// <param name="cleanupFailures">Value of <see cref="CleanupFailures"/>.</param>
        public UnityTempFileManagerMetrics(
            int activeFiles,
            int pendingDeleteQueueDepth,
            long created,
            long deleted,
            long startupSweepDeleted,
            long cleanupRetries,
            long cleanupFailures)
        {
            ActiveFiles = activeFiles;
            PendingDeleteQueueDepth = pendingDeleteQueueDepth;
            Created = created;
            Deleted = deleted;
            StartupSweepDeleted = startupSweepDeleted;
            CleanupRetries = cleanupRetries;
            CleanupFailures = cleanupFailures;
        }

        /// <summary>Paths reserved and not yet released. A streamed clip holds its path until it is destroyed.</summary>
        public int ActiveFiles { get; }

        /// <summary>Released files waiting for the delete worker.</summary>
        public int PendingDeleteQueueDepth { get; }

        /// <summary>Paths reserved since the session started, whether or not a file was written.</summary>
        public long Created { get; }

        /// <summary>
        /// Released files deleted since the session started. A file that no longer existed counts too.
        /// </summary>
        public long Deleted { get; }

        /// <summary>
        /// Files of ended sessions removed by the startup sweep; updated once, when the sweep ends.
        /// </summary>
        public long StartupSweepDeleted { get; }

        /// <summary>Deletes that failed and had retries left, since the session started.</summary>
        public long CleanupRetries { get; }

        /// <summary>
        /// Files whose delete was given up since the session started, because the retries or the retry queue
        /// were exhausted.
        /// </summary>
        public long CleanupFailures { get; }
    }

    /// <summary>
    /// Centralized temp-file lifecycle manager for Unity content handlers.
    /// </summary>
    public sealed class UnityTempFileManager
    {
        private const string RootFolderName = "TurboHTTP";
        private const string AudioFolderName = "audio";
        private const string FilePrefix = "turbohttp-audio-";
        private const string SessionPrefix = "session-";
        private const string OwnerMarkerSuffix = ".owner";

        // How long a session whose owner cannot be probed is kept (#1005).
        internal static readonly TimeSpan UnknownOwnerMaxAge = TimeSpan.FromDays(1);

        // Never held while logging: a log handler runs app code, which may use this class or AudioClipHandler,
        // whose lock is taken before this one (#1004).
        private readonly object _gate = new object();
        private readonly HashSet<string> _activeFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<DeleteWorkItem> _deleteQueue = new Queue<DeleteWorkItem>();
        private readonly Func<string, bool> _tryDelete;

        private UnityTempFileManagerOptions _options = new UnityTempFileManagerOptions();
        private SemaphoreSlim _ioLimiter;

        private bool _deleteWorkerRunning;
        private int _startupSweepStarted;
        private Task _startupSweep = Task.CompletedTask;

        // This session's subdirectory of the root (#1005); guarded by _gate. Its owner marker is
        // written on the first reservation, before any file of the session exists.
        private string _sessionName = NewSessionName();
        private bool _sessionOwnerWritten;

        private long _created;
        private long _deleted;
        private long _startupSweepDeleted;
        private long _cleanupRetries;
        private long _cleanupFailures;

        private static UnityTempFileManager s_shared;

        /// <summary>The manager the audio handlers use, created on first access (#965).</summary>
        public static UnityTempFileManager Shared => Volatile.Read(ref s_shared) ?? CreateShared();

        private static UnityTempFileManager CreateShared()
        {
            var created = new UnityTempFileManager();
            return Interlocked.CompareExchange(ref s_shared, created, null) ?? created;
        }

        // Resets an existing manager and never creates one (#965).
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStaticState()
        {
            Volatile.Read(ref s_shared)?.Reset();
        }

        // Starts a new session. A startup sweep of the previous one may still run (Enter Play Mode
        // without a domain reload); it re-reads the session name, so it keeps the new session's files.
        internal void Reset()
        {
            lock (_gate)
            {
                _activeFiles.Clear();
                _deleteQueue.Clear();
                _options = new UnityTempFileManagerOptions();
                _deleteWorkerRunning = false;
                _sessionName = NewSessionName();
                _sessionOwnerWritten = false;
                Interlocked.Exchange(ref _startupSweepStarted, 0);
                Interlocked.Exchange(ref _created, 0);
                Interlocked.Exchange(ref _deleted, 0);
                Interlocked.Exchange(ref _startupSweepDeleted, 0);
                Interlocked.Exchange(ref _cleanupRetries, 0);
                Interlocked.Exchange(ref _cleanupFailures, 0);

                // Never disposed: a write from before the reset may still hold or wait on it (#1006).
                _ioLimiter = new SemaphoreSlim(_options.MaxConcurrentIo, _options.MaxConcurrentIo);
            }
        }

        // Internal for tests that need an instance of their own; the package uses Shared.
        internal UnityTempFileManager()
            : this(TryDeleteNow)
        {
        }

        // Test seam: tryDelete replaces the file delete of the delete worker.
        internal UnityTempFileManager(Func<string, bool> tryDelete)
        {
            _tryDelete = tryDelete;
            _ioLimiter = new SemaphoreSlim(_options.MaxConcurrentIo, _options.MaxConcurrentIo);
        }

        /// <summary>
        /// Returns a copy of the options in use. Changing it has no effect until it is passed to
        /// <see cref="Configure"/>. Callable from any thread.
        /// </summary>
        public UnityTempFileManagerOptions GetOptions()
        {
            lock (_gate)
            {
                return _options.Clone();
            }
        }

        /// <summary>
        /// Replaces the options. Prefer <see cref="AudioClipHandler.Configure"/>, which sets the same values
        /// together with the other audio options. Callable from any thread.
        /// </summary>
        /// <remarks>
        /// The options are copied. For <see cref="Shared"/> the values are the ones
        /// <see cref="AudioClipHandler.GetOptions"/> reports, and a later <see cref="AudioClipHandler.Configure"/>
        /// replaces them. Reserved paths stay reserved when <see cref="UnityTempFileManagerOptions.MaxActiveFiles"/>
        /// is lowered, and writes and deletes in progress keep the slot they started with.
        /// </remarks>
        /// <param name="options">The new options.</param>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException">
        /// A value is out of range (<see cref="UnityTempFileManagerOptions.Validate"/>); nothing is changed.
        /// </exception>
        public void Configure(UnityTempFileManagerOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            var clone = options.Clone();
            clone.Validate();

            lock (_gate)
            {
                var currentIo = _options.MaxConcurrentIo;
                _options = clone;

                if (clone.MaxConcurrentIo != currentIo)
                {
                    // The replaced limiter is left to the GC, never disposed: in-flight operations
                    // captured it and still wait on or release it (#1006). Until they finish, old and
                    // new limiters admit operations side by side.
                    _ioLimiter = new SemaphoreSlim(clone.MaxConcurrentIo, clone.MaxConcurrentIo);
                }
            }
        }

        // Each operation waits on and releases the instance returned here, so a Configure in between
        // cannot make it release a different semaphore.
        internal SemaphoreSlim GetIoLimiter()
        {
            lock (_gate)
            {
                return _ioLimiter;
            }
        }

        /// <summary>
        /// Starts the removal of temp files left by sessions whose owner process is gone (a crashed or
        /// killed instance, or an earlier session of this process). Files of the current session and of
        /// another running instance of the same app, which shares the temp root, are kept. Runs once
        /// per session, started by the first audio use and not at startup (#965), on the thread pool:
        /// this method returns before the files are deleted, and
        /// <see cref="UnityTempFileManagerMetrics.StartupSweepDeleted"/> is updated when the sweep ends.
        /// </summary>
        public void EnsureStartupSweep()
        {
            if (Interlocked.Exchange(ref _startupSweepStarted, 1) != 0)
                return;

            _ = StartSweep(GetRootPath(), ProbeOwnerProcess);
        }

        /// <summary>The last started startup sweep; never faults. For tests.</summary>
        internal Task StartupSweep => Volatile.Read(ref _startupSweep);

        // All file I/O and process probing of the sweep happens on the pool thread (#952).
        internal Task StartSweep(string root, Func<TempSessionOwner, TempSessionOwnerState> probe)
        {
            var sessionName = SessionName;
            var sweep = Task.Run(() => RunSweep(root, sessionName, probe));
            Volatile.Write(ref _startupSweep, sweep);
            return sweep;
        }

        private void RunSweep(
            string root,
            string startedBySession,
            Func<TempSessionOwner, TempSessionOwnerState> probe)
        {
            try
            {
                var current = ReadCurrentProcessOwner();
                var nowUtc = DateTime.UtcNow;
                var deleted = SweepStaleSessions(
                    root,
                    IsCurrentSession,
                    ownerFile => IsSessionOwnerGone(ownerFile, current, probe, nowUtc));

                lock (_gate)
                {
                    // A reset in between cleared the metrics for the next session.
                    if (IsCurrentSession(startedBySession))
                        Interlocked.Add(ref _startupSweepDeleted, deleted);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning(
                    "[TurboHTTP] Temp-file startup sweep encountered an error: " + ex.Message);
            }
        }

        private bool IsCurrentSession(string sessionName)
        {
            return string.Equals(sessionName, SessionName, StringComparison.Ordinal);
        }

        /// <summary>
        /// Reserves a unique path in this session's temp directory. The file is not created: write it with
        /// <see cref="WriteBytesAsync(string, ReadOnlyMemory{byte}, CancellationToken)"/>. The caller owns the path
        /// and must pass it to <see cref="ReleaseAndScheduleDelete"/>, also when the write failed.
        /// </summary>
        /// <remarks>
        /// The first call of a session also starts the sweep of <see cref="EnsureStartupSweep"/> and writes the
        /// session's owner marker on the calling thread.
        /// </remarks>
        /// <param name="extension">
        /// File extension, with or without the leading dot; <c>.bin</c> when null, empty or whitespace.
        /// </param>
        /// <param name="path">The reserved full path, or null when the method returns false.</param>
        /// <returns>
        /// <see langword="false"/> when <see cref="UnityTempFileManagerOptions.MaxActiveFiles"/> paths are
        /// reserved already.
        /// </returns>
        public bool TryReservePath(string extension, out string path)
        {
            EnsureStartupSweep();
            return TryReservePath(GetRootPath(), extension, out path);
        }

        internal bool TryReservePath(string root, string extension, out string path)
        {
            if (string.IsNullOrWhiteSpace(extension))
                extension = ".bin";
            if (!extension.StartsWith(".", StringComparison.Ordinal))
                extension = "." + extension;

            string ownerWarning;
            lock (_gate)
            {
                if (_activeFiles.Count >= _options.MaxActiveFiles)
                {
                    path = null;
                    return false;
                }

                ownerWarning = EnsureSessionOwnerLocked(root);

                var token = Guid.NewGuid().ToString("N");
                var shard = ComputeShard(token, _options.ShardCount);
                var directory = Path.Combine(root, _sessionName, shard);
                path = Path.Combine(directory, FilePrefix + token + extension);

                _activeFiles.Add(path);
                _created++;
            }

            if (ownerWarning != null)
                Debug.LogWarning(ownerWarning);

            return true;
        }

        /// <summary>
        /// Writes <paramref name="payload"/> to <paramref name="path"/>, creating the directory and replacing an
        /// existing file. Waits for one of the <see cref="UnityTempFileManagerOptions.MaxConcurrentIo"/> slots
        /// first.
        /// </summary>
        /// <remarks>
        /// A write that fails or is canceled can leave a partial file; release the path as usual to delete it.
        /// </remarks>
        /// <param name="path">The target file, normally one from <see cref="TryReservePath(string, out string)"/>.</param>
        /// <param name="payload">The bytes to write; must stay valid and unchanged until the task completes.</param>
        /// <param name="cancellationToken">Cancels the wait for a slot and the write.</param>
        /// <returns>A task that completes when the file is written and closed.</returns>
        /// <exception cref="ArgumentException"><paramref name="path"/> is null, empty or whitespace.</exception>
        public Task WriteBytesAsync(
            string path,
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken)
        {
            return WriteBytesAsync(path, new ReadOnlySequence<byte>(payload), cancellationToken);
        }

        /// <summary>
        /// Writes <paramref name="payload"/> segment by segment, without copying it into one array
        /// (#954). Its memory must stay valid until the returned task completes.
        /// </summary>
        internal async Task WriteBytesAsync(
            string path,
            ReadOnlySequence<byte> payload,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("Path cannot be null or empty.", nameof(path));

            var limiter = GetIoLimiter();
            await limiter.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    await WriteSegmentsAsync(file, payload, cancellationToken).ConfigureAwait(false);
                    file.Flush();
                }
            }
            finally
            {
                limiter.Release();
            }
        }

        internal static async Task WriteSegmentsAsync(
            Stream destination,
            ReadOnlySequence<byte> payload,
            CancellationToken cancellationToken)
        {
            foreach (var segment in payload)
            {
                if (!segment.IsEmpty)
                    await destination.WriteAsync(segment, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Ends the reservation of <paramref name="path"/> and queues the file for deletion on the thread pool.
        /// Returns at once and reports no failure: a failed delete is retried
        /// (<see cref="UnityTempFileManagerOptions.CleanupRetryCount"/>) and then logged as a warning.
        /// </summary>
        /// <param name="path">
        /// A path from <see cref="TryReservePath(string, out string)"/> whose file is closed. The file is deleted
        /// even when this manager did not reserve the path. Null, empty or whitespace is ignored.
        /// </param>
        public void ReleaseAndScheduleDelete(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;

            lock (_gate)
            {
                _activeFiles.Remove(path);
                _deleteQueue.Enqueue(new DeleteWorkItem(path, 0));

                if (_deleteWorkerRunning)
                    return;

                _deleteWorkerRunning = true;
                _ = Task.Run(ProcessDeleteQueueAsync);
            }
        }

        /// <summary>
        /// Returns a consistent snapshot of the counters. They start at zero with each session (player start or
        /// Play Mode entry). Callable from any thread.
        /// </summary>
        public UnityTempFileManagerMetrics GetMetrics()
        {
            lock (_gate)
            {
                return new UnityTempFileManagerMetrics(
                    activeFiles: _activeFiles.Count,
                    pendingDeleteQueueDepth: _deleteQueue.Count,
                    created: _created,
                    deleted: _deleted,
                    startupSweepDeleted: _startupSweepDeleted,
                    cleanupRetries: _cleanupRetries,
                    cleanupFailures: _cleanupFailures);
            }
        }

        private async Task ProcessDeleteQueueAsync()
        {
            while (true)
            {
                DeleteWorkItem workItem;
                UnityTempFileManagerOptions options;
                SemaphoreSlim limiter;

                lock (_gate)
                {
                    if (_deleteQueue.Count == 0)
                    {
                        _deleteWorkerRunning = false;
                        return;
                    }

                    workItem = _deleteQueue.Dequeue();
                    options = _options.Clone();
                    limiter = _ioLimiter;
                }

                await limiter.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    if (_tryDelete(workItem.Path))
                    {
                        lock (_gate)
                        {
                            _deleted++;
                        }

                        continue;
                    }
                }
                finally
                {
                    limiter.Release();
                }

                if (workItem.Attempt >= options.CleanupRetryCount)
                {
                    lock (_gate)
                    {
                        _cleanupFailures++;
                    }

                    Debug.LogWarning(
                        "[TurboHTTP] Temp-file cleanup permanently failed for '" +
                        workItem.Path +
                        "'. It will be retried on next startup sweep.");

                    continue;
                }

                bool abandoned;
                lock (_gate)
                {
                    _cleanupRetries++;
                    abandoned = _deleteQueue.Count >= _options.MaxActiveFiles * 2;

                    if (abandoned)
                        _cleanupFailures++;
                    else
                        _deleteQueue.Enqueue(new DeleteWorkItem(workItem.Path, workItem.Attempt + 1));
                }

                if (abandoned)
                {
                    Debug.LogWarning(
                        "[TurboHTTP] Delete queue depth limit reached. " +
                        "Abandoning retry for temp file.");
                }

                if (options.CleanupRetryDelay > TimeSpan.Zero)
                {
                    await Task.Delay(options.CleanupRetryDelay).ConfigureAwait(false);
                }
            }
        }

        private static bool TryDeleteNow(string path)
        {
            try
            {
                if (!File.Exists(path))
                    return true;

                File.Delete(path);
                return true;
            }
            catch
            {
                return false;
            }
        }

        // Test seam: this session's directory name under the root.
        internal string SessionName
        {
            get
            {
                lock (_gate)
                {
                    return _sessionName;
                }
            }
        }

        // Returns the warning the caller logs after it released _gate, or null.
        private string EnsureSessionOwnerLocked(string root)
        {
            if (_sessionOwnerWritten)
                return null;

            _sessionOwnerWritten = true;
            try
            {
                Directory.CreateDirectory(root);
                File.WriteAllText(OwnerMarkerPath(root, _sessionName), ReadCurrentProcessOwner().Format());
                return null;
            }
            catch (Exception ex)
            {
                // The files still work; without a marker another instance's sweep treats them as stale.
                return "[TurboHTTP] Temp-file session marker could not be written: " + ex.Message;
            }
        }

        private static string NewSessionName()
        {
            return SessionPrefix + Guid.NewGuid().ToString("N");
        }

        private static string OwnerMarkerPath(string root, string sessionName)
        {
            return Path.Combine(root, sessionName + OwnerMarkerSuffix);
        }

        // Per-session layout (#1005): root/session-<id>.owner holds "<pid> <start ticks>" of the owning
        // process and is written before root/session-<id>/ exists. A session whose owner is gone is
        // deleted with its marker; a session directory without a marker is the leftover of an
        // interrupted cleanup; files of the earlier layout (root/<shard>/) are deleted as before.
        // isOwnSession is asked right before each deletion, because the sweep runs beside reservations
        // and a static reset can start another session meanwhile (#952). A session is current before
        // its marker or directory exists, and its name is never reused, so a "no" cannot go stale.
        // Returns the number of temp files deleted.
        internal static int SweepStaleSessions(
            string root,
            Func<string, bool> isOwnSession,
            Func<string, bool> isOwnerGone)
        {
            if (!Directory.Exists(root))
                return 0;

            var deleted = 0;
            var markers = Directory.GetFiles(root, SessionPrefix + "*" + OwnerMarkerSuffix, SearchOption.TopDirectoryOnly);
            for (var i = 0; i < markers.Length; i++)
            {
                var name = Path.GetFileName(markers[i]);
                if (!name.StartsWith(SessionPrefix, StringComparison.Ordinal) ||
                    !name.EndsWith(OwnerMarkerSuffix, StringComparison.Ordinal))
                {
                    continue;
                }

                var sessionName = name.Substring(0, name.Length - OwnerMarkerSuffix.Length);
                if (isOwnSession(sessionName) ||
                    !isOwnerGone(markers[i]))
                {
                    continue;
                }

                if (TryDeleteSessionDirectory(Path.Combine(root, sessionName), ref deleted))
                    TryDeleteNow(markers[i]);
            }

            var directories = Directory.GetDirectories(root, "*", SearchOption.TopDirectoryOnly);
            for (var i = 0; i < directories.Length; i++)
            {
                var name = Path.GetFileName(directories[i]);
                if (name.StartsWith(SessionPrefix, StringComparison.Ordinal))
                {
                    if (!isOwnSession(name) &&
                        !File.Exists(OwnerMarkerPath(root, name)))
                    {
                        TryDeleteSessionDirectory(directories[i], ref deleted);
                    }

                    continue;
                }

                var legacyFiles = Directory.GetFiles(directories[i], FilePrefix + "*", SearchOption.AllDirectories);
                for (var j = 0; j < legacyFiles.Length; j++)
                {
                    if (TryDeleteNow(legacyFiles[j]))
                        deleted++;
                }
            }

            return deleted;
        }

        private static bool TryDeleteSessionDirectory(string directory, ref int deleted)
        {
            try
            {
                if (!Directory.Exists(directory))
                    return true;

                var files = Directory.GetFiles(directory, "*", SearchOption.AllDirectories);
                for (var i = 0; i < files.Length; i++)
                {
                    if (TryDeleteNow(files[i]) &&
                        Path.GetFileName(files[i]).StartsWith(FilePrefix, StringComparison.Ordinal))
                    {
                        deleted++;
                    }
                }

                Directory.Delete(directory, true);
                return true;
            }
            catch
            {
                // Kept with its marker; the next sweep retries.
                return false;
            }
        }

        // A marker that cannot be read or whose owner cannot be probed (no process API on the
        // platform) counts as gone only once it is older than UnknownOwnerMaxAge.
        internal static bool IsSessionOwnerGone(
            string ownerMarkerPath,
            TempSessionOwner currentProcess,
            Func<TempSessionOwner, TempSessionOwnerState> probe,
            DateTime nowUtc)
        {
            var state = TempSessionOwnerState.Unknown;
            try
            {
                if (TempSessionOwner.TryParse(File.ReadAllText(ownerMarkerPath), out var owner))
                {
                    // Another session of this same process was abandoned by a static reset (Enter Play
                    // Mode); the single-directory sweep before #1005 removed those files as well.
                    state = owner.IsSameProcessAs(currentProcess) ? TempSessionOwnerState.Gone : probe(owner);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            if (state != TempSessionOwnerState.Unknown)
                return state == TempSessionOwnerState.Gone;

            try
            {
                return File.Exists(ownerMarkerPath) &&
                       nowUtc - File.GetLastWriteTimeUtc(ownerMarkerPath) > UnknownOwnerMaxAge;
            }
            catch
            {
                return false;
            }
        }

        // Gone: no process has the PID, or the PID was reused by a process started at another time.
        // Unknown: the platform cannot look processes up. Only a positive "no such process" is Gone,
        // because Gone deletes files.
        internal static TempSessionOwnerState ProbeOwnerProcess(TempSessionOwner owner)
        {
            return ProbeOwnerProcess(owner, SendNullSignal, ReadStartTimeUtcTicks);
        }

        // sendNullSignal: see SendNullSignal. readStartTime: see ReadStartTimeUtcTicks. The signal decides
        // whether the process exists, because on a Posix IL2CPP player Process.GetProcessById returns a
        // process for every PID and never reports a missing one (#1486). /proc is no substitute: Android
        // mounts it with hidepid=2, which hides a live second process of the same app unless it is dumpable,
        // and the processes of a release app are not.
        internal static TempSessionOwnerState ProbeOwnerProcess(
            TempSessionOwner owner,
            Func<int, int> sendNullSignal,
            Func<int, long> readStartTime)
        {
            if (!owner.IsKnown)
                return TempSessionOwnerState.Unknown;

            var error = sendNullSignal(owner.ProcessId);
            if (error == PosixNoSuchProcess)
                return TempSessionOwnerState.Gone;

            // EPERM: the process exists and belongs to another user.
            var exists = error == 0 || error == PosixNotPermitted;
            if (!exists && error != NullSignalUnavailable)
                return TempSessionOwnerState.Unknown;

            long started;
            try
            {
                started = readStartTime(owner.ProcessId);
            }
            catch (ArgumentException)
            {
                // Mono looks a PID up in /proc, which can hide a process that the signal found.
                return exists ? TempSessionOwnerState.Alive : TempSessionOwnerState.Gone;
            }
            catch
            {
                return exists ? TempSessionOwnerState.Alive : TempSessionOwnerState.Unknown;
            }

            // The PID is live. Without both start times a reused PID cannot be told apart: keep its files.
            return owner.StartTimeUtcTicks == 0 ||
                   started == 0 ||
                   TempSessionOwner.StartTimesMatch(started, owner.StartTimeUtcTicks)
                ? TempSessionOwnerState.Alive
                : TempSessionOwnerState.Gone;
        }

        // Same values on Linux, Android, macOS and iOS.
        internal const int PosixNotPermitted = 1; // EPERM
        internal const int PosixNoSuchProcess = 3; // ESRCH
        internal const int NullSignalUnavailable = -1;

        // kill(pid, 0) sends nothing and only checks that the process exists. Returns 0, the errno, or
        // NullSignalUnavailable where there is no kill (Windows) or it cannot be called.
        internal static int SendNullSignal(int processId)
        {
            // 0 and negative values address process groups.
            if (processId <= 0 || Path.DirectorySeparatorChar != '/')
                return NullSignalUnavailable;

            try
            {
                return NativeLibc.Kill(processId, 0) == 0 ? 0 : Marshal.GetLastWin32Error();
            }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException)
            {
                // Glibc's "libc.so" is a linker script, present only with the development files: use the versioned name.
            }

            try
            {
                return NativeLibc.KillGlibc(processId, 0) == 0 ? 0 : Marshal.GetLastWin32Error();
            }
            catch
            {
                return NullSignalUnavailable;
            }
        }

        private static class NativeLibc
        {
            [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
            internal static extern int Kill(int processId, int signal);

            [DllImport("libc.so.6", EntryPoint = "kill", SetLastError = true)]
            internal static extern int KillGlibc(int processId, int signal);
        }

        // 0 when the process exists but its start time is unreadable (access denied, or not implemented by
        // the player). Throws ArgumentException when the process API reports no such process.
        private static long ReadStartTimeUtcTicks(int processId)
        {
            using (var process = System.Diagnostics.Process.GetProcessById(processId))
            {
                return ReadStartTimeUtcTicks(process);
            }
        }

        private static long ReadStartTimeUtcTicks(System.Diagnostics.Process process)
        {
            try
            {
                return process.StartTime.ToUniversalTime().Ticks;
            }
            catch
            {
                return 0;
            }
        }

        internal static TempSessionOwner ReadCurrentProcessOwner()
        {
            try
            {
                using (var process = System.Diagnostics.Process.GetCurrentProcess())
                {
                    // An unknown start time is recorded as 0: liveness then rests on the PID alone.
                    return new TempSessionOwner(process.Id, ReadStartTimeUtcTicks(process));
                }
            }
            catch
            {
                return default;
            }
        }

        private static string ComputeShard(string token, int shardCount)
        {
            if (string.IsNullOrEmpty(token) || shardCount <= 1)
                return "00";

            unchecked
            {
                var hash = 17;
                for (var i = 0; i < token.Length; i++)
                {
                    hash = (hash * 31) + token[i];
                }

                var shard = (hash & int.MaxValue) % shardCount;
                return shard.ToString("D2");
            }
        }

        private static string s_rootPath;

        // The platform paths are main-thread only (Application.temporaryCachePath; the Android
        // Context is reached through the activity), but files are reserved from the continuation
        // of a network read, which runs on a worker; the path is resolved once up front on the main
        // thread, where AndroidJniThread runs the JNI work inline. This stays a startup hook (#965): the public
        // synchronous TryReservePath may be the first use on a worker, which cannot wait for the main thread.
        // It stores the path only; the manager and the sweep come with the first audio use.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void CacheRootPath()
        {
            Volatile.Write(ref s_rootPath, ReadRootPath());
        }

        private static string GetRootPath()
        {
            var cached = Volatile.Read(ref s_rootPath);
            if (cached != null)
                return cached;

            cached = ReadRootPath();
            Volatile.Write(ref s_rootPath, cached);
            return cached;
        }

        private static string ReadRootPath()
        {
            return ResolveRootPath(UnityTempRootPlatform.Instance);
        }

        /// <summary>
        /// Resolves the temp audio root, <c>&lt;base&gt;/TurboHTTP/audio</c> (#1007). On an Android
        /// player the base is the app-internal cache directory, <c>Context.getCacheDir()</c>
        /// (<c>/data/user/&lt;user&gt;/&lt;package&gt;/cache</c>): no other app can read or replace
        /// files there at any API level. <c>Application.temporaryCachePath</c> is not used on Android
        /// because Unity maps it to the external app cache
        /// (<c>/storage/emulated/0/Android/data/&lt;package&gt;/cache</c>) when external storage is
        /// available, and on API 29 and lower (before scoped storage is enforced) any app holding
        /// the storage permissions can read and write that directory. If the internal directory
        /// cannot be resolved (a JNI failure, no activity), the root falls back to
        /// <c>Application.temporaryCachePath</c> with a warning, so audio downloads keep working.
        /// Every other platform, and the Editor with the Android target, uses
        /// <c>Application.temporaryCachePath</c>. Main thread only.
        /// </summary>
        internal static string ResolveRootPath(ITempRootPlatform platform)
        {
            if (platform == null)
                throw new ArgumentNullException(nameof(platform));

            string baseDirectory = null;
            if (platform.IsAndroidPlayer)
            {
                string failure = null;
                try
                {
                    baseDirectory = platform.GetAndroidInternalCacheDirectory();
                    if (string.IsNullOrEmpty(baseDirectory))
                        failure = "no directory returned";
                }
                catch (Exception ex)
                {
                    baseDirectory = null;
                    failure = ex.GetType().Name;
                }

                if (failure != null)
                {
                    Debug.LogWarning(
                        "[TurboHTTP] Could not resolve the Android app-internal cache directory (" + failure +
                        "); audio temp files fall back to Application.temporaryCachePath.");
                }
            }

            if (string.IsNullOrEmpty(baseDirectory))
                baseDirectory = platform.GetTemporaryCachePath();

            return Path.Combine(baseDirectory, RootFolderName, AudioFolderName);
        }

        private readonly struct DeleteWorkItem
        {
            public DeleteWorkItem(string path, int attempt)
            {
                Path = path;
                Attempt = attempt;
            }

            public string Path { get; }
            public int Attempt { get; }
        }
    }

    /// <summary>
    /// The platform directories <see cref="UnityTempFileManager.ResolveRootPath"/> chooses between
    /// (#1007); injected so the choice is testable off-device. Members are read on the Unity main
    /// thread.
    /// </summary>
    internal interface ITempRootPlatform
    {
        /// <summary>True in an Android player (never in the Editor).</summary>
        bool IsAndroidPlayer { get; }

        /// <summary>
        /// The absolute path of <c>Context.getCacheDir()</c>, the app-internal cache directory, or
        /// null when it is unavailable. May throw on a JNI failure.
        /// </summary>
        string GetAndroidInternalCacheDirectory();

        /// <summary><c>Application.temporaryCachePath</c>.</summary>
        string GetTemporaryCachePath();
    }

    /// <summary>
    /// The real <see cref="ITempRootPlatform"/>: Unity's paths, and on Android players the
    /// activity's <c>getCacheDir()</c> queried through <c>AndroidJniThread</c>
    /// (inline on the main thread, which Unity keeps attached to the Java VM).
    /// </summary>
    internal sealed class UnityTempRootPlatform : ITempRootPlatform
    {
        internal static readonly UnityTempRootPlatform Instance = new UnityTempRootPlatform();

        private UnityTempRootPlatform()
        {
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        public bool IsAndroidPlayer => true;

        public string GetAndroidInternalCacheDirectory()
        {
            string path = null;
            Mobile.Android.AndroidJniThread.Shared.Invoke(() =>
            {
                using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
                if (activity == null)
                    return false;

                using var cacheDir = activity.Call<AndroidJavaObject>("getCacheDir");
                if (cacheDir == null)
                    return false;

                path = cacheDir.Call<string>("getAbsolutePath");
                return true;
            });
            return path;
        }
#else
        public bool IsAndroidPlayer => false;

        public string GetAndroidInternalCacheDirectory() => null;
#endif

        public string GetTemporaryCachePath() => Application.temporaryCachePath;
    }

    internal enum TempSessionOwnerState
    {
        Alive,
        Gone,
        Unknown
    }

    /// <summary>
    /// Process that owns a temp-file session directory (#1005). A zero process id means unknown.
    /// </summary>
    internal readonly struct TempSessionOwner
    {
        // Start times are derived from OS counters and may differ slightly between reads.
        private static readonly long StartTimeToleranceTicks = TimeSpan.FromSeconds(2).Ticks;

        public TempSessionOwner(int processId, long startTimeUtcTicks)
        {
            ProcessId = processId;
            StartTimeUtcTicks = startTimeUtcTicks;
        }

        public int ProcessId { get; }

        /// <summary>Process start time in UTC ticks; 0 when it could not be read.</summary>
        public long StartTimeUtcTicks { get; }

        public bool IsKnown => ProcessId > 0;

        public bool IsSameProcessAs(TempSessionOwner other)
        {
            return IsKnown &&
                   ProcessId == other.ProcessId &&
                   StartTimeUtcTicks != 0 &&
                   StartTimesMatch(StartTimeUtcTicks, other.StartTimeUtcTicks);
        }

        public string Format()
        {
            return ProcessId.ToString(CultureInfo.InvariantCulture) + " " +
                   StartTimeUtcTicks.ToString(CultureInfo.InvariantCulture);
        }

        public static bool TryParse(string text, out TempSessionOwner owner)
        {
            owner = default;
            if (string.IsNullOrWhiteSpace(text))
                return false;

            var parts = text.Trim().Split(' ');
            if (parts.Length != 2 ||
                !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var processId) ||
                !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var started) ||
                processId <= 0)
            {
                return false;
            }

            owner = new TempSessionOwner(processId, started);
            return true;
        }

        internal static bool StartTimesMatch(long a, long b)
        {
            return Math.Abs(a - b) <= StartTimeToleranceTicks;
        }
    }
}
