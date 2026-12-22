#if TURBOHTTP_UNITASK
using System;
using System.Collections;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;
using TurboHTTP.UniTask;
using UnityEngine;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.UniTaskAdapter
{
    /// <summary>
    /// #945: the HTTP UniTask adapters return the response on the main thread for every
    /// <see cref="PlayerLoopTiming"/>, Update included, also when the call starts on a worker thread.
    /// Frame-bounded waits, so a regression fails instead of hanging.
    /// </summary>
    public class UniTaskPlayerLoopTimingTests
    {
        private const string Url = "https://example.test/resource";
        private const int MaxFramesPerTiming = 3000;

        /// <summary>
        /// The transport answers only after the worker registered its continuation. With an immediate answer
        /// the player loop can complete the UniTask first, and the await then continues inline on the worker
        /// (#1644), which says nothing about the thread the adapter returned on.
        /// </summary>
        [UnityTest]
        public IEnumerator AsUniTask_StartedOnWorker_ResumesOnMainThread_ForEveryTiming()
        {
            if (!Application.isPlaying)
                Assert.Ignore("[env] PlayerLoopTiming phases run only in Play Mode.");

            var mainThread = Thread.CurrentThread.ManagedThreadId;
            var wrongThread = new List<string>();

            foreach (PlayerLoopTiming timing in Enum.GetValues(typeof(PlayerLoopTiming)))
            {
                var registered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var resumedOn = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var client = NewClient(new MockTransport(async (req, ctx, ct) =>
                {
                    await registered.Task.ConfigureAwait(false);
                    return new UHttpResponse(HttpStatusCode.OK, null, new byte[] { 1, 2, 3 }, TimeSpan.Zero, req);
                }));

                var call = Task.Run(() =>
                {
                    var awaiter = client.Get(Url).AsUniTask(playerLoopTiming: timing).GetAwaiter();
                    awaiter.OnCompleted(() =>
                    {
                        try
                        {
                            using var response = awaiter.GetResult();
                            Assert.That(response.Body.Length, Is.EqualTo(3));
                            resumedOn.TrySetResult(Thread.CurrentThread.ManagedThreadId);
                        }
                        catch (Exception ex)
                        {
                            resumedOn.TrySetException(ex);
                        }
                    });
                    registered.TrySetResult(true);
                    return resumedOn.Task;
                });

                for (int frame = 0; frame < MaxFramesPerTiming && !call.IsCompleted; frame++)
                    yield return null;

                AssertSucceeded(call, timing);
                if (call.Result != mainThread)
                    wrongThread.Add(timing + " resumed on thread " + call.Result);
            }

            CollectionAssert.IsEmpty(wrongThread, "every timing resumes on the main thread (" + mainThread + ")");
        }

        /// <summary>
        /// #1644: the documented limit. An await that finds the UniTask already completed stays on its thread,
        /// for every timing, and SwitchToMainThread is the way back.
        /// </summary>
        [UnityTest]
        public IEnumerator AsUniTask_AwaitedOnWorkerAfterCompletion_StaysOnWorkerUntilSwitched_ForEveryTiming()
        {
            if (!Application.isPlaying)
                Assert.Ignore("[env] PlayerLoopTiming phases run only in Play Mode.");

            var mainThread = Thread.CurrentThread.ManagedThreadId;
            using var client = NewClient(new MockTransport(HttpStatusCode.OK, body: new byte[] { 1, 2, 3 }));

            foreach (PlayerLoopTiming timing in Enum.GetValues(typeof(PlayerLoopTiming)))
            {
                var start = Task.Run(() => new[] { client.Get(Url).AsUniTask(playerLoopTiming: timing) });
                for (int frame = 0; frame < MaxFramesPerTiming && !start.IsCompleted; frame++)
                    yield return null;
                AssertSucceeded(start, timing);

                var pending = start.Result[0];
                for (int frame = 0; frame < MaxFramesPerTiming && !pending.Status.IsCompleted(); frame++)
                    yield return null;
                Assert.IsTrue(pending.Status.IsCompleted(), timing + ": the response was not returned within the frame bound");

                var call = Task.Run(async () =>
                {
                    var worker = Thread.CurrentThread.ManagedThreadId;
                    using var response = await pending;
                    var afterAwait = Thread.CurrentThread.ManagedThreadId;
                    await Cysharp.Threading.Tasks.UniTask.SwitchToMainThread();
                    return new[] { worker, afterAwait, Thread.CurrentThread.ManagedThreadId };
                });
                for (int frame = 0; frame < MaxFramesPerTiming && !call.IsCompleted; frame++)
                    yield return null;
                AssertSucceeded(call, timing);

                Assert.That(call.Result[1], Is.EqualTo(call.Result[0]), timing + ": a completed UniTask continues inline");
                Assert.That(call.Result[2], Is.EqualTo(mainThread), timing + ": SwitchToMainThread returns to the main thread");
            }
        }

        [UnityTest]
        public IEnumerator AsUniTask_UpdateOnMainThread_ResumesOnMainThread()
        {
            return Cysharp.Threading.Tasks.UniTask.ToCoroutine(async () =>
            {
                var mainThread = Thread.CurrentThread.ManagedThreadId;
                using var client = NewClient(new MockTransport(HttpStatusCode.OK, body: new byte[] { 1, 2, 3 }));

                using var response = await client.Get(Url).AsUniTask(playerLoopTiming: PlayerLoopTiming.Update);

                Assert.That(Thread.CurrentThread.ManagedThreadId, Is.EqualTo(mainThread));
                Assert.That(response.Body.Length, Is.EqualTo(3));
            });
        }

        private static UHttpClient NewClient(MockTransport transport)
        {
            return new UHttpClient(new UHttpClientOptions { Transport = transport, DisposeTransport = true });
        }

        private static void AssertSucceeded(Task call, PlayerLoopTiming timing)
        {
            Assert.IsTrue(call.IsCompleted, timing + ": the call did not complete within the frame bound");
            if (call.IsFaulted)
                Assert.Fail(timing + ": " + call.Exception.GetBaseException());
        }
    }
}
#endif
