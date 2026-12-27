using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Tests.WebSocket;
using TurboHTTP.Unity.WebSocket;
using TurboHTTP.WebSocket;
using UnityEngine;
using UnityEngine.TestTools;
using Debug = UnityEngine.Debug;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// #1132 / #99 device row: the WebSocket keep-alive across real application suspensions. The peer answers
    /// every Ping late (<see cref="PongDelay"/>, inside <see cref="PongTimeout"/>), so a suspension can start
    /// with a Ping outstanding: on resume the client's expired pong deadline and the peer's late Pong
    /// race, which is the ordering the issue says only a device shows. The connection must stay open through
    /// every resume. Runs only under <c>--suspend-cycles</c> of <c>Tools~/unity/run-ios-player.sh</c> or
    /// <c>run-device-tests.sh</c>, which backgrounds and foregrounds the app after
    /// <c>TURBOHTTP_SUSPEND_READY</c>; the main thread keeps yielding so the player answers its lifecycle events.
    /// Each Ping is announced (<c>TURBOHTTP_SUSPEND_PING_IN_FLIGHT</c>) for the Android driver, which stops the
    /// process on one. A run in which no long freeze started with a Ping outstanding is inconclusive, and both
    /// drivers fail on that (#2002).
    /// </summary>
    public sealed class DeviceSuspendResumeTests
    {
        internal const int Cycles = 5;
        private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan PongTimeout = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan PongDelay = TimeSpan.FromMilliseconds(1500);
        private const float RunBoundSeconds = 300f;
        private const float SettleSeconds = 4f;

        private readonly SuspendPingRecord _record = new SuspendPingRecord();
        private volatile bool _stop;
        private Task _cleanup;
        private readonly TaskCompletionSource<bool> _textFrame =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile string _textPayload;

        [UnityTest, Explicit("needs the --suspend-cycles driver of run-device-tests.sh or run-ios-player.sh to background the app (#1132, #99)")]
        [Category("DeviceSuspend")]
        [Timeout(600000)] // UnityTest's default 180 s is shorter than RunBoundSeconds plus the settle and send waits
        public IEnumerator KeepAlive_AppSuspendedWithLatePongs_StaysOpenThroughEveryResume()
        {
            WebSocketResumeListener.Install();
            var options = new WebSocketConnectionOptions
            {
                HandshakeTimeout = TimeSpan.FromSeconds(5),
                CloseHandshakeTimeout = TimeSpan.FromSeconds(2),
                PingInterval = PingInterval,
                PongTimeout = PongTimeout,
                IdleTimeout = TimeSpan.Zero
            }.AllowLoopbackCleartext();

            var peer = new InMemoryWebSocketPeer { AnswerPings = false };
            var connection = new WebSocketConnection();
            Task pump = null;
            try
            {
                yield return WaitForTask(
                    connection.ConnectAsync(new Uri("ws://localhost/suspend"), peer, options, CancellationToken.None),
                    10f, "connect");
                pump = Task.Run(() => PumpAsync(peer));
                // A background-thread heartbeat tells a frozen process from a paused player loop: the
                // player stops rendering in the background even where the OS keeps the process running.
                new Thread(Heartbeat) { IsBackground = true, Name = "suspend-heartbeat" }.Start();

                // Suspension gaps: the Stopwatch time of the last frame before and the first frame after.
                var gaps = new List<(long Start, long End)>();
                long lastResume = WebSocketConnection.ApplicationResumedTimestamp;
                long lastFrame = Stopwatch.GetTimestamp();
                float deadline = Time.realtimeSinceStartup + RunBoundSeconds;
                Debug.Log("TURBOHTTP_SUSPEND_READY cycles=" + Cycles + " stop-on=ping");

                while (gaps.Count < Cycles && Time.realtimeSinceStartup < deadline)
                {
                    yield return null;
                    long now = Stopwatch.GetTimestamp();
                    Assert.AreEqual(WebSocketState.Open, connection.State,
                        "closed after " + gaps.Count + " resume(s): " + connection.TerminalError);

                    long resumed = WebSocketConnection.ApplicationResumedTimestamp;
                    if (resumed != lastResume)
                    {
                        lastResume = resumed;
                        gaps.Add((lastFrame, now));
                        Debug.Log("TURBOHTTP_SUSPEND_RESUMED n=" + gaps.Count + " gap=" + Seconds(now - lastFrame) + "s");
                    }

                    lastFrame = now;
                }

                Assert.AreEqual(Cycles, gaps.Count, "the driver did not suspend and resume the app " + Cycles + " times");

                // Give every expired deadline time to fire after the last resume.
                float settle = Time.realtimeSinceStartup + SettleSeconds;
                while (Time.realtimeSinceStartup < settle)
                {
                    yield return null;
                    Assert.AreEqual(WebSocketState.Open, connection.State,
                        "closed after the last resume: " + connection.TerminalError);
                }

                // The pump owns the peer's frame queue: it hands the first data frame over.
                yield return WaitForTask(connection.SendTextAsync("after-resume", CancellationToken.None), 10f, "send");
                yield return WaitForTask(_textFrame.Task, 15f, "the peer receiving the post-resume text");
                Assert.AreEqual("after-resume", _textPayload);

                long pongTimeout = (long)(PongTimeout.TotalSeconds * Stopwatch.Frequency);
                var count = _record.Count(pongTimeout);
                Debug.Log("TURBOHTTP_SUSPEND_RESULT resumes=" + gaps.Count + " process-freezes=" + count.Freezes
                    + " with-ping-outstanding=" + count.WithPingOutstanding
                    + " longest-freeze=" + Seconds(count.Longest).ToString("F1")
                    + "s grace-waits=" + connection.KeepAlivePongGraceWaits
                    + " liveness-extensions=" + connection.KeepAliveLivenessExtensions);
                string inconclusive = _record.InconclusiveReason(pongTimeout);
                if (inconclusive != null)
                    Assert.Inconclusive(inconclusive + " (#2002)");
            }
            finally
            {
                // An iterator cannot yield in finally: UnityTearDown awaits the cleanup.
                _stop = true;
                _cleanup = CleanupAsync(connection, peer, pump);
            }
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            if (_cleanup != null)
                yield return WaitForTask(_cleanup, 15f, "cleanup");
        }

        private static async Task CleanupAsync(WebSocketConnection connection, InMemoryWebSocketPeer peer, Task pump)
        {
            try
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                peer.Dispose();
            }

            if (pump != null)
                await pump.ConfigureAwait(false);
        }

        // Records every stretch of more than a second in which this thread did not run: a process freeze.
        private void Heartbeat()
        {
            long last = Stopwatch.GetTimestamp();
            while (!_stop)
            {
                Thread.Sleep(50);
                long now = Stopwatch.GetTimestamp();
                if (now - last > Stopwatch.Frequency)
                    _record.AddFreeze(last, now);
                last = now;
            }
        }

        // Reads the client's frames; announces each Ping, answers it after PongDelay and records when.
        private async Task PumpAsync(InMemoryWebSocketPeer peer)
        {
            var replies = new List<Task>();
            while (!_stop)
            {
                InMemoryWebSocketPeer.ReceivedFrame frame;
                try
                {
                    frame = await peer.ReadFrameAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    continue;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                if (frame.Opcode == WebSocketOpcode.Text)
                {
                    _textPayload = Encoding.UTF8.GetString(frame.Payload);
                    _textFrame.TrySetResult(true);
                    continue;
                }

                if (frame.Opcode != WebSocketOpcode.Ping)
                    continue;

                int number = _record.AddPing(Stopwatch.GetTimestamp());
                replies.Add(ReplyLateAsync(peer, frame.Payload, number));
                Debug.Log("TURBOHTTP_SUSPEND_PING_IN_FLIGHT n=" + number);
            }

            await Task.WhenAll(replies).ConfigureAwait(false);
        }

        private async Task ReplyLateAsync(InMemoryWebSocketPeer peer, byte[] payload, int number)
        {
            await Task.Delay(PongDelay).ConfigureAwait(false);
            if (_stop)
                return;
            try
            {
                await peer.SendFrameAsync(WebSocketOpcode.Pong, payload, fin: true).ConfigureAwait(false);
            }
            catch (Exception) when (_stop)
            {
                return;
            }

            _record.SetPong(number, Stopwatch.GetTimestamp());
        }

        private static double Seconds(long ticks) => (double)ticks / Stopwatch.Frequency;

        private static IEnumerator WaitForTask(Task task, float timeoutSeconds, string what)
        {
            float deadline = Time.realtimeSinceStartup + timeoutSeconds;
            yield return new WaitUntil(() => task.IsCompleted || Time.realtimeSinceStartup > deadline);

            Assert.IsTrue(task.IsCompleted, "Timed out waiting for " + what + ".");
            if (task.IsFaulted)
                Assert.Fail(what + " failed: " + task.Exception?.GetBaseException());
        }
    }
}
