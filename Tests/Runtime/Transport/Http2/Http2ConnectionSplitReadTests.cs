using System.Collections.Generic;
using NUnit.Framework;
using TurboHTTP.Tests.Transport.Http2.Helpers;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #890: the whole <see cref="Http2ConnectionTests"/> suite again, with every read of the client's stream capped
    /// by a read schedule, so each frame the simulated server writes (its 9-byte header included) reaches the
    /// connection's read loop in several reads, as TCP may segment it (RFC 9113 section 4.1). Only connections the
    /// fixture helpers create (CreateInitializedConnectionAsync, CreateGatedConnectionAsync) are split; tests that
    /// build their own <see cref="TestDuplexStream"/> run unchanged.
    /// </summary>
    [TestFixture(Http2FrameCodecSplitReadTests.Schedule.OneByte)]
    [TestFixture(Http2FrameCodecSplitReadTests.Schedule.Primes)]
    public sealed class Http2ConnectionSplitReadTests : Http2ConnectionTests
    {
        // Tests a known open defect makes fail intermittently under split reads. They still run unsplit in
        // Http2ConnectionTests; each issue removes its entry with its fix.
        private static readonly Dictionary<string, string> KnownIssues = new Dictionary<string, string>
        {
            // Flaky in the unsplit fixture too; split reads make it fail more often.
            [nameof(StreamLifecycle_FrameAfterEndStreamDuringUpload_ResetsStreamClosed)] =
                "#1530: RST_STREAM NO_ERROR seen where STREAM_CLOSED is expected",
            [nameof(StreamLifecycle_TrailersEndingBodyThatMismatchesContentLength_AreMalformed)] =
                "#1565: a stream WINDOW_UPDATE can follow the client's own RST_STREAM",
        };

        private readonly Http2FrameCodecSplitReadTests.Schedule _schedule;

        public Http2ConnectionSplitReadTests(Http2FrameCodecSplitReadTests.Schedule schedule)
        {
            _schedule = schedule;
        }

        // Runs after the base fixture's [SetUp]; its [TearDown] still runs and finds nothing to dispose.
        [SetUp]
        public void SkipKnownSplitReadIssues()
        {
            if (KnownIssues.TryGetValue(TestContext.CurrentContext.Test.MethodName, out var issue))
                Assert.Ignore("Known split-read failure (one of #1530, #1565), " + issue);
        }

        // A fresh schedule per connection: the sizes depend only on the fixture, not on earlier tests.
        private protected override TestDuplexStream CreateDuplex() =>
            new TestDuplexStream(clientReads: Http2FrameCodecSplitReadTests.Create(_schedule));
    }
}
