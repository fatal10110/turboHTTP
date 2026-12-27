using System;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    // #1719, #2000: what the message of a failed pool leak check says about the loops, and that the read loop records a
    // step only when a stream read has to wait.
    public partial class Http2ConnectionTests
    {
        [Test]
        public void ReleaseState_ReadsThatCompleteAtOnceRecordNoStep()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                // In Http2ConnectionSplitReadTests a write of the server arrives in reads of a byte or a few: the first
                // one waits, all others complete at once.
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                await TestWait.UntilAsync(() => ReadLoopWaitStep(conn) > 0, "the read loop does not wait for a stream read");
                int before = ReadLoopWaitStep(conn);

                var serverCodec = new Http2FrameCodec(serverStream);
                await serverCodec.WriteFrameAsync(new Http2Frame
                {
                    Type = Http2FrameType.Ping,
                    Flags = Http2FrameFlags.None,
                    StreamId = 0,
                    Payload = new byte[8],
                    Length = 8
                }, cts.Token);
                var ack = await serverCodec.ReadFrameAsync(16384, cts.Token);
                Assert.AreEqual(Http2FrameType.Ping, ack.Type);

                await TestWait.UntilAsync(() => ReadLoopWaitStep(conn) > before, "the read loop does not wait again");
                // The end of the first wait and the start of the next one per write (the codec may write the header and
                // the payload apart), not two steps for each of the 17 bytes.
                Assert.LessOrEqual(ReadLoopWaitStep(conn) - before, 4, conn.DescribeReleaseStateForTest());
            });
        }

        // A runtime may run the callbacks of a token in any order (Mono reuses freed slots). The callback that is
        // registered after the delay started stands for one that runs out of the order of registration.
        [Test]
        public void ReleaseState_NamesTheDelayCallbackThatBlocksCancel([Values] bool registeredWhenTheDelayStarts)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                using var entered = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                var delayToken = CancellationToken.None;
                void RegisterBlockingCallback() => delayToken.Register(() =>
                {
                    entered.Set();
                    release.Wait(10000);
                });
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token,
                    testTuning: new Http2Connection.TestTuning
                    {
                        TimerDelay = (delay, ct) =>
                        {
                            if (delay == LoopPingInterval)
                            {
                                delayToken = ct;
                                if (registeredWhenTheDelayStarts)
                                    RegisterBlockingCallback();
                            }

                            return Task.Delay(delay, ct);
                        }
                    });
                var request = SendGetAsync(conn, "/open", cts.Token);
                await ReadHeaderBlockAsync(new Http2FrameCodec(serverStream), cts.Token);
                await TestWait.UntilAsync(() => LoopWaits(conn, "keep-alive", "waits for its delay")
                        && LoopWaits(conn, "maintenance", "waits for its delay"),
                    "the timer loops do not wait");
                if (!registeredWhenTheDelayStarts)
                    RegisterBlockingCallback();
                StringAssert.Contains("keep-alive (begin=none, end=none)", conn.DescribeReleaseStateForTest());

                var disposing = new Thread(() => conn.Dispose()) { IsBackground = true };
                disposing.Start();
                string thread = "thread " + disposing.ManagedThreadId;
                try
                {
                    Assert.IsTrue(entered.Wait(10000), "the callback did not run");
                    StringAssert.Contains($"keep-alive (begin={thread}, end=none)", conn.DescribeReleaseStateForTest());
                }
                finally
                {
                    release.Set();
                }

                Assert.IsTrue(disposing.Join(10000));
                await AssertLoopsEndedAsync(conn);
                await AssertFailsWithHttpErrorAsync(request, cts.Token);
                string state = conn.DescribeReleaseStateForTest();
                StringAssert.Contains($"keep-alive (begin={thread}, end={thread})", state);
                StringAssert.Contains($"maintenance (begin={thread}, end={thread})", state);
                StringAssert.Contains("idle close (begin=none, end=none)", state);
            });
        }

        [Test]
        public void ReleaseState_NamesTheIdleCloseDelayCallback()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, _, clock) = await CreateIdleClosingConnectionAsync(cts.Token);
                await WaitForIdleWaitAsync(conn, clock, cts.Token);

                DisposeOnOwnThread(conn, null);

                await AssertLoopsEndedAsync(conn);
                StringAssert.IsMatch(@"idle close \(begin=thread \d+, end=thread \d+\)", conn.DescribeReleaseStateForTest());
            });
        }

        // The two waits of Http2LivenessProbe.AwaitProbeAsync: a caller with a token waits for the probe or the token, one
        // without only for the probe.
        [Test]
        public void ReleaseState_NamesTheWaitInsideAPingCycle()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var clock = new VirtualTimerClock();
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token, testTuning: clock.Tune());
                var serverCodec = new Http2FrameCodec(serverStream);
                var request = SendGetAsync(conn, "/open", cts.Token);
                await ReadHeaderBlockAsync(serverCodec, cts.Token);
                await TestWait.UntilAsync(() => clock.Pending(LoopPingInterval) == 1, "the keep-alive loop does not wait");
                clock.Advance(LoopPingInterval);
                Assert.AreEqual(Http2FrameType.Ping, (await serverCodec.ReadFrameAsync(16384, cts.Token)).Type);
                await TestWait.UntilAsync(() => LoopWaits(conn, "keep-alive", "waits for its PING cycle"),
                    "the keep-alive loop does not wait for the PING ACK");
                var withoutToken = conn.RunLivenessCycleAsync(CancellationToken.None);

                string pending = conn.DescribeReleaseStateForTest();
                StringAssert.Contains("WaitingForActivation [waits for the probe or its token: WaitingForActivation, for ", pending);
                StringAssert.Contains("for a probe WaitingForActivation, token callback (begin=none, end=none)", pending);
                StringAssert.Contains("WaitingForActivation [waits for the probe: WaitingForActivation, for ", pending);
                StringAssert.Contains("PING deadline callback (begin=none, end=none)", pending);

                DisposeOnOwnThread(conn, null);

                await AssertLoopsEndedAsync(conn);
                await AssertFailsWithHttpErrorAsync(request, cts.Token);
                await TestWait.UntilAsync(() => withoutToken.IsCanceled, "the wait without a token does not end with the probe");
                string ended = conn.DescribeReleaseStateForTest();
                StringAssert.IsMatch(@"for a probe Canceled, token callback \(begin=thread \d+, end=thread \d+\)", ended);
                StringAssert.IsMatch(@"PING deadline callback \(begin=thread \d+, end=thread \d+\)", ended);
            });
        }

        /// <summary>The step number of the read loop's stream read while it waits for one, else 0.</summary>
        private static int ReadLoopWaitStep(Http2Connection conn)
        {
            var match = Regex.Match(conn.DescribeReleaseStateForTest(),
                @"read loop WaitingForActivation \[waits for a stream read, step (\d+), since thread \d+\]");
            return match.Success ? int.Parse(match.Groups[1].Value) : 0;
        }
    }
}
