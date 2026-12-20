using System;
using System.Collections.Generic;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.Observability;

namespace TurboHTTP.Tests.Observability
{
    /// <summary>
    /// #1063: the reporter's reachable output is the shared ByteArrayPool line; there is no
    /// ObjectPool registration path left. Reports are produced through the internal
    /// <c>Report</c> hook, so no timer or wall-clock wait is involved.
    /// </summary>
    [TestFixture]
    public class PoolHealthReporterTests
    {
        [Test]
        public void Report_LogsHeaderAndByteArrayPoolLineOnly()
        {
            var logs = new List<string>();
            using (var reporter = new PoolHealthReporter(logs.Add, TimeSpan.FromHours(1)))
            {
                reporter.Report();
            }

            Assert.AreEqual(1, logs.Count);
            var lines = logs[0].Split('\n');
            Assert.AreEqual(2, lines.Length, logs[0]);
            Assert.AreEqual("[TurboHTTP][Pools]", lines[0].TrimEnd('\r'));
            StringAssert.StartsWith("  ByteArrayPool | Active=", lines[1]);
            StringAssert.Contains(" | +Rent=", lines[1]);
            StringAssert.Contains(" | +Return=", lines[1]);
            StringAssert.Contains(" | ClearOnReturn=", lines[1]);
        }

        [Test]
        public void Report_RentBetweenReports_ShowsPositiveRentDelta()
        {
            var logs = new List<string>();
            using (var reporter = new PoolHealthReporter(logs.Add, TimeSpan.FromHours(1)))
            {
                reporter.Report();
                var buffer = ByteArrayPool.Rent(64);
                ByteArrayPool.Return(buffer);
                reporter.Report();
            }

            Assert.AreEqual(2, logs.Count);
            Assert.GreaterOrEqual(ReadField(logs[1], "+Rent="), 1, logs[1]);
            Assert.GreaterOrEqual(ReadField(logs[1], "+Return="), 1, logs[1]);
        }

        [Test]
        public void Start_AfterDispose_Throws()
        {
            var reporter = new PoolHealthReporter(_ => { }, TimeSpan.FromHours(1));
            reporter.Dispose();

            Assert.Throws<ObjectDisposedException>(reporter.Start);
        }

        private static long ReadField(string report, string key)
        {
            int start = report.IndexOf(key, StringComparison.Ordinal);
            Assert.GreaterOrEqual(start, 0, report);
            start += key.Length;
            int end = start;
            while (end < report.Length && (char.IsDigit(report[end]) || report[end] == '-'))
                end++;
            return long.Parse(report.Substring(start, end - start));
        }
    }
}
