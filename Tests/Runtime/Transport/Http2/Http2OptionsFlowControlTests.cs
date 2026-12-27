using System;
using System.IO;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #679: the HTTP/2 receive flow-control surface. InitialWindowSize is bounded by 1 and 2^31-1
    /// (RFC 9113 Sections 6.5.2 and 6.9.1); the connection-level receive window is derived from
    /// InitialWindowSize and StreamingOptions.MaxConnectionBufferedBytes instead of a hidden 1 MiB; the
    /// per-stream receive buffer is capped at what one stream can ever buffer.
    /// </summary>
    [TestFixture]
    public class Http2OptionsFlowControlTests
    {
        private const int OneMiB = 1024 * 1024;
        private const int DefaultConnectionBufferBytes = 8 * OneMiB;

        [Test]
        public void InitialWindowSize_AcceptsOneToTheRfcMaximum_RejectsBelowOne()
        {
            Assert.AreEqual(int.MaxValue, Http2Options.MaxInitialWindowSize, "RFC 9113 Section 6.5.2: 2^31-1");
            Assert.AreEqual((1L << 31) - 1, Http2Options.MaxInitialWindowSize);

            var options = new Http2Options();
            options.InitialWindowSize = 1;
            Assert.AreEqual(1, options.InitialWindowSize);
            options.InitialWindowSize = Http2Options.MaxInitialWindowSize;
            Assert.AreEqual(int.MaxValue, options.InitialWindowSize);

            Assert.Throws<ArgumentOutOfRangeException>(() => options.InitialWindowSize = 0);
            Assert.Throws<ArgumentOutOfRangeException>(() => options.InitialWindowSize = -1);
            Assert.Throws<ArgumentOutOfRangeException>(() => options.InitialWindowSize = int.MinValue);
            Assert.AreEqual(int.MaxValue, options.InitialWindowSize, "a rejected value keeps the previous one");
        }

        [Test]
        public void ConnectionWindow_DefaultsToOneMiB()
        {
            using var conn = Create(new Http2Options(), new StreamingOptions());
            Assert.AreEqual(OneMiB, conn.ConnectionReceiveWindowTarget);
        }

        [Test]
        public void ConnectionWindow_GrowsWithInitialWindowSize()
        {
            // A stream window above 1 MiB gets a connection window that lets one stream use all of it.
            using var conn = Create(new Http2Options { InitialWindowSize = 4 * OneMiB }, new StreamingOptions());
            Assert.AreEqual(4 * OneMiB, conn.ConnectionReceiveWindowTarget);
        }

        [Test]
        public void ConnectionWindow_IsCappedByTheConnectionBuffer()
        {
            using var capped = Create(
                new Http2Options { InitialWindowSize = 4 * OneMiB },
                new StreamingOptions { MaxConnectionBufferedBytes = 2 * OneMiB });
            Assert.AreEqual(2 * OneMiB, capped.ConnectionReceiveWindowTarget);

            using var huge = Create(new Http2Options { InitialWindowSize = int.MaxValue }, new StreamingOptions());
            Assert.AreEqual(DefaultConnectionBufferBytes, huge.ConnectionReceiveWindowTarget);
        }

        [Test]
        public void ConnectionWindow_NeverBelowTheProtocolInitialWindow()
        {
            // RFC 9113 Section 6.9.2: the connection window starts at 65535 and is never targeted lower.
            using var conn = Create(new Http2Options(), new StreamingOptions { MaxConnectionBufferedBytes = 1000 });
            Assert.AreEqual(65535, conn.ConnectionReceiveWindowTarget);
        }

        [Test]
        public void PerStreamBuffer_DefaultsToTheStreamWindow_SmallerWindowUsesThePreferredSize()
        {
            using var defaults = Create(new Http2Options(), new StreamingOptions());
            Assert.AreEqual(OneMiB, defaults.PerStreamReceiveBufferBytes);

            using var small = Create(new Http2Options { InitialWindowSize = 65535 }, new StreamingOptions());
            Assert.AreEqual(256 * 1024, small.PerStreamReceiveBufferBytes);
        }

        [Test]
        public void PerStreamBuffer_RaisedToTheStreamWindow()
        {
            using var conn = Create(new Http2Options { InitialWindowSize = 3 * OneMiB }, new StreamingOptions());
            Assert.AreEqual(3 * OneMiB, conn.PerStreamReceiveBufferBytes);
        }

        [Test]
        public void PerStreamBuffer_CappedAtWhatOneStreamCanBuffer()
        {
            // The connection grants no window above MaxConnectionBufferedBytes, so one stream holds at most
            // that budget plus one connection window plus one frame; a 2 GiB window no longer sets a 2 GiB cap.
            using var conn = Create(new Http2Options { InitialWindowSize = int.MaxValue }, new StreamingOptions());
            long ceiling = (long)DefaultConnectionBufferBytes + conn.ConnectionReceiveWindowTarget + 16384;
            Assert.AreEqual(ceiling, conn.PerStreamReceiveBufferBytes);

            using var preferred = Create(
                new Http2Options(),
                new StreamingOptions { DefaultHttp2PerStreamReceiveBufferBytes = int.MaxValue, MaxConnectionBufferedBytes = OneMiB });
            Assert.AreEqual(OneMiB + OneMiB + 16384, preferred.PerStreamReceiveBufferBytes);
        }

        [Test]
        public void TestTuning_ReplacesTheDerivedLimits()
        {
            var tuning = new Http2Connection.TestTuning
            {
                PerStreamReceiveBufferBytes = 1024,
                MaxConnectionBufferedBytes = 47 * 1024,
                StallTimeoutMilliseconds = 250,
            };
            var options = new Http2Options();
            using var conn = new Http2Connection(Stream.Null, options, new StreamingOptions(), tuning);
            Assert.AreEqual(1024, conn.PerStreamReceiveBufferBytes);
            Assert.AreEqual(47 * 1024, conn.MaxConnectionBufferedBytes);
            Assert.AreEqual(250, conn.StallTimeoutMilliseconds);
            Assert.AreEqual(65535, conn.ConnectionReceiveWindowTarget);
            Assert.IsTrue(options.IsDefault(), "test tuning does not configure the public options");
        }

        private static Http2Connection Create(Http2Options options, StreamingOptions streamingOptions) =>
            new Http2Connection(Stream.Null, options, streamingOptions);
    }
}
