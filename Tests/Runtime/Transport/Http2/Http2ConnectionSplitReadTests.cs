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
        private readonly Http2FrameCodecSplitReadTests.Schedule _schedule;

        public Http2ConnectionSplitReadTests(Http2FrameCodecSplitReadTests.Schedule schedule)
        {
            _schedule = schedule;
        }

        // A fresh schedule per connection: the sizes depend only on the fixture, not on earlier tests.
        private protected override TestDuplexStream CreateDuplex() =>
            new TestDuplexStream(clientReads: Http2FrameCodecSplitReadTests.Create(_schedule));
    }
}
