using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Cache;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Cache
{
    // #502: Dispose only flips a flag; operations racing it complete or fail with ObjectDisposedException, never hang,
    // and their cleanup never throws.
    [TestFixture]
    public class MemoryCacheStorageDisposeTests
    {
        private static CacheEntry Entry(string key)
        {
            return new CacheEntry(
                key,
                HttpStatusCode.OK,
                new HttpHeaders(),
                new byte[] { 1, 2, 3 },
                DateTime.UtcNow,
                expiresAtUtc: null,
                eTag: "\"v1\"",
                lastModified: null,
                responseUrl: null,
                varyHeaders: null,
                varyKey: null,
                staleWhileRevalidate: null,
                mustRevalidate: false);
        }

        [Test]
        public void DisposeDuringContendedGetAndSet_NoOperationHangsOrFailsOtherwise()
        {
            Task.Run(async () =>
            {
                for (int iteration = 0; iteration < 50; iteration++)
                {
                    var storage = new MemoryCacheStorage(maxEntries: 16);
                    var operations = 0;
                    var contended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var workers = new Task[8];
                    for (int w = 0; w < workers.Length; w++)
                    {
                        var worker = w;
                        workers[w] = Task.Run(async () =>
                        {
                            for (int i = 0; ; i++)
                            {
                                var key = "k" + ((worker * 7 + i) % 32).ToString(System.Globalization.CultureInfo.InvariantCulture);
                                try
                                {
                                    if ((i & 1) == 0)
                                        await storage.SetAsync(key, Entry(key)).ConfigureAwait(false);
                                    else
                                        await storage.GetAsync(key).ConfigureAwait(false);
                                }
                                catch (ObjectDisposedException)
                                {
                                    return;
                                }

                                if (Interlocked.Increment(ref operations) == 2000)
                                    contended.TrySetResult(true);

                                // Every operation completes synchronously, so yield to let the Dispose continuation
                                // and the other workers run on a small thread pool.
                                await Task.Yield();
                            }
                        });
                    }

                    var all = Task.WhenAll(workers);
                    await Task.WhenAny(contended.Task, all).ConfigureAwait(false);
                    storage.Dispose();

                    // A watchdog, not synchronization: every worker ends at its first ObjectDisposedException.
                    var finished = await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(10))).ConfigureAwait(false);
                    Assert.AreSame(all, finished, "an operation racing Dispose never completed (iteration " + iteration + ")");
                    await all.ConfigureAwait(false);
                }
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void OperationsAfterDispose_FailWithObjectDisposed()
        {
            var storage = new MemoryCacheStorage();
            Assert.IsTrue(storage.SetAsync("k", Entry("k")).IsCompleted, "operations complete synchronously");
            storage.Dispose();
            storage.Dispose();

            AssertDisposed(storage.GetAsync("k"));
            AssertDisposed(storage.SetAsync("k", Entry("k")));
            AssertDisposed(storage.RemoveAsync("k"));
            AssertDisposed(storage.ClearAsync());
            AssertDisposed(storage.GetCountAsync());
            AssertDisposed(storage.GetSizeAsync());
        }

        private static void AssertDisposed(Task task)
        {
            Assert.IsTrue(task.IsFaulted);
            Assert.IsInstanceOf<ObjectDisposedException>(task.Exception.InnerException);
        }
    }
}
