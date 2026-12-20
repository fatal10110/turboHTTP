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

        [UnityTest]
        public IEnumerator AsUniTask_StartedOnWorker_ResumesOnMainThread_ForEveryTiming()
        {
            if (!Application.isPlaying)
                Assert.Ignore("[env] PlayerLoopTiming phases run only in Play Mode.");

            var mainThread = Thread.CurrentThread.ManagedThreadId;
            var wrongThread = new List<string>();
            using var client = new UHttpClient(new UHttpClientOptions
            {
                Transport = new MockTransport(HttpStatusCode.OK, body: new byte[] { 1, 2, 3 }),
                DisposeTransport = true
            });

            foreach (PlayerLoopTiming timing in Enum.GetValues(typeof(PlayerLoopTiming)))
            {
                var continuationThread = 0;
                var call = Task.Run(async () =>
                {
                    using var response = await client.Get(Url).AsUniTask(playerLoopTiming: timing);
                    continuationThread = Thread.CurrentThread.ManagedThreadId;
                    Assert.That(response.Body.Length, Is.EqualTo(3));
                });

                for (int frame = 0; frame < MaxFramesPerTiming && !call.IsCompleted; frame++)
                    yield return null;

                Assert.IsTrue(call.IsCompleted, timing + ": the call did not complete within the frame bound");
                if (call.IsFaulted)
                    Assert.Fail(timing + ": " + call.Exception.GetBaseException());
                if (continuationThread != mainThread)
                    wrongThread.Add(timing + " resumed on thread " + continuationThread);
            }

            CollectionAssert.IsEmpty(wrongThread, "every timing resumes on the main thread (" + mainThread + ")");
        }

        [UnityTest]
        public IEnumerator AsUniTask_UpdateOnMainThread_ResumesOnMainThread()
        {
            return Cysharp.Threading.Tasks.UniTask.ToCoroutine(async () =>
            {
                var mainThread = Thread.CurrentThread.ManagedThreadId;
                using var client = new UHttpClient(new UHttpClientOptions
                {
                    Transport = new MockTransport(HttpStatusCode.OK, body: new byte[] { 1, 2, 3 }),
                    DisposeTransport = true
                });

                using var response = await client.Get(Url).AsUniTask(playerLoopTiming: PlayerLoopTiming.Update);

                Assert.That(Thread.CurrentThread.ManagedThreadId, Is.EqualTo(mainThread));
                Assert.That(response.Body.Length, Is.EqualTo(3));
            });
        }
    }
}
#endif
