using System;
using System.IO;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Unity;
using UnityEngine;

namespace TurboHTTP.Tests.Files
{
    /// <summary>
    /// The audio temp-file manager logs its warnings without holding its lock (#1004): a log handler is app code and
    /// may wait for another thread that uses the manager. The log handler here is managed, so the tests also run in
    /// the Unity-free harness.
    /// </summary>
    [TestFixture]
    public class TempFileWarningLockTests
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

        private ILogHandler _originalHandler;

        [SetUp]
        public void SetUp()
        {
            _originalHandler = Debug.unityLogger.logHandler;
        }

        [TearDown]
        public void TearDown()
        {
            Debug.unityLogger.logHandler = _originalHandler;
        }

        [Test]
        public void SessionMarkerWarning_IsLoggedOutsideTheLock()
        {
            // A root below a regular file cannot be created, so the marker write fails.
            var blocker = Path.Combine(Path.GetTempPath(), "turbohttp-warning-lock-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(blocker, string.Empty);
            try
            {
                var manager = new UnityTempFileManager();
                var log = new ProbingLogHandler(_originalHandler, "session marker could not be written", manager);
                Debug.unityLogger.logHandler = log;

                Assert.IsTrue(manager.TryReservePath(Path.Combine(blocker, "root"), ".wav", out var path));

                Assert.IsNotNull(path);
                AssertLoggedOutsideTheLock(log);
            }
            finally
            {
                File.Delete(blocker);
            }
        }

        [Test]
        public void DeleteQueueLimitWarning_IsLoggedOutsideTheLock()
        {
            using var firstDeleteEntered = new ManualResetEventSlim();
            using var releaseFirstDelete = new ManualResetEventSlim();
            var manager = new UnityTempFileManager(path =>
            {
                if (path != "first")
                    return true;

                firstDeleteEntered.Set();
                releaseFirstDelete.Wait(Bound);
                return false;
            });
            manager.Configure(new UnityTempFileManagerOptions
            {
                MaxActiveFiles = 1,
                CleanupRetryDelay = TimeSpan.Zero
            });
            var log = new ProbingLogHandler(_originalHandler, "Delete queue depth limit reached", manager);
            Debug.unityLogger.logHandler = log;

            // While the first delete is held, two more fill the queue (twice MaxActiveFiles), so its retry is dropped.
            manager.ReleaseAndScheduleDelete("first");
            Assert.IsTrue(firstDeleteEntered.Wait(Bound), "The delete worker did not start.");
            manager.ReleaseAndScheduleDelete("second");
            manager.ReleaseAndScheduleDelete("third");
            releaseFirstDelete.Set();

            AssertLoggedOutsideTheLock(log);
            Assert.AreEqual(1, manager.GetMetrics().CleanupFailures);
        }

        private static void AssertLoggedOutsideTheLock(ProbingLogHandler log)
        {
            Assert.IsTrue(log.Logged.Wait(Bound + Bound), "The warning was not logged.");
            Assert.IsTrue(log.OtherThreadGotTheLock, "The warning was logged while the manager's lock was held.");
        }

        // On the expected warning, lets another thread take the manager's lock and waits for it.
        private sealed class ProbingLogHandler : ILogHandler
        {
            private readonly ILogHandler _inner;
            private readonly string _expected;
            private readonly UnityTempFileManager _manager;

            internal ProbingLogHandler(ILogHandler inner, string expected, UnityTempFileManager manager)
            {
                _inner = inner;
                _expected = expected;
                _manager = manager;
            }

            internal ManualResetEventSlim Logged { get; } = new ManualResetEventSlim();

            internal bool OtherThreadGotTheLock { get; private set; }

            public void LogFormat(LogType logType, UnityEngine.Object context, string format, params object[] args)
            {
                if (string.Format(format, args).IndexOf(_expected, StringComparison.Ordinal) < 0)
                {
                    _inner.LogFormat(logType, context, format, args);
                    return;
                }

                var other = new Thread(() => _manager.GetOptions()) { IsBackground = true };
                other.Start();
                OtherThreadGotTheLock = other.Join(Bound);
                Logged.Set();
            }

            public void LogException(Exception exception, UnityEngine.Object context)
            {
                _inner.LogException(exception, context);
            }
        }
    }
}
