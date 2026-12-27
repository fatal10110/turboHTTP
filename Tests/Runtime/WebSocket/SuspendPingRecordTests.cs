using NUnit.Framework;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>What a suspend run counts as evidence (#2002), with made-up timestamps in milliseconds.</summary>
    public sealed class SuspendPingRecordTests
    {
        private const long PongTimeout = 2000;

        // One freeze from 10000 to 20000 as the 50 ms heartbeat sees it, and one Ping.
        private static SuspendPingRecord Record(long ping, long pong, long freezeEnd = 20000)
        {
            var record = new SuspendPingRecord();
            int number = record.AddPing(ping);
            Assert.AreEqual(1, number);
            if (pong != 0)
                record.SetPong(number, pong);
            record.AddFreeze(10000, freezeEnd);
            return record;
        }

        [TestCase(9000, 20100, TestName = "Outstanding_PongAfterTheFreeze")]
        [TestCase(9000, 0, TestName = "Outstanding_PongNeverSent")]
        [TestCase(9000, 19990, TestName = "Outstanding_OverduePongSentBeforeTheHeartbeatRanAgain")]
        [TestCase(10020, 20100, TestName = "Outstanding_PingSentAfterTheLastHeartbeat")]
        public void FreezeWithPingOutstanding_IsEvidence(long ping, long pong)
        {
            var record = Record(ping, pong);

            Assert.AreEqual((1, 1, 10000L), record.Count(PongTimeout));
            Assert.IsNull(record.InconclusiveReason(PongTimeout));
        }

        [TestCase(8000, 9500, TestName = "NotOutstanding_PongBeforeTheFreeze")]
        [TestCase(8000, 10020, TestName = "NotOutstanding_PongSentAfterTheLastHeartbeat")]
        [TestCase(19990, 21500, TestName = "NotOutstanding_PingSentBeforeTheHeartbeatRanAgain")]
        [TestCase(20100, 0, TestName = "NotOutstanding_PingAfterTheFreeze")]
        public void FreezeWithoutPingOutstanding_IsInconclusive(long ping, long pong)
        {
            var record = Record(ping, pong);

            Assert.AreEqual((1, 0, 10000L), record.Count(PongTimeout));
            StringAssert.Contains("started with a Ping outstanding", record.InconclusiveReason(PongTimeout));
        }

        [Test]
        public void FreezeWithinThePongTimeout_IsInconclusive()
        {
            var record = Record(9000, 0, freezeEnd: 11500);

            Assert.AreEqual((1, 0, 1500L), record.Count(PongTimeout));
            StringAssert.Contains("never froze for longer than the pong timeout", record.InconclusiveReason(PongTimeout));
        }

        [Test]
        public void NoFreeze_IsInconclusive()
        {
            var record = new SuspendPingRecord();
            record.AddPing(9000);

            StringAssert.Contains("never froze for longer than the pong timeout", record.InconclusiveReason(PongTimeout));
        }

        [Test]
        public void OneFreezeOfSeveralWithPingOutstanding_IsEvidence()
        {
            var record = Record(8000, 9500);
            record.AddPing(29000);
            record.AddFreeze(30000, 40000);

            Assert.AreEqual((2, 1, 10000L), record.Count(PongTimeout));
            Assert.IsNull(record.InconclusiveReason(PongTimeout));
        }
    }
}
