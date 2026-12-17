using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;
using TurboHTTP.Unity;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// #1002: the download helpers read the Unity data roots from a main-thread startup cache, so a
    /// call from a thread-pool thread never touches Application.* there.
    /// </summary>
    public class UnityDownloadRootTests
    {
        private string _savedPersistent;
        private string _savedTemporary;
        private string _root;

        [SetUp]
        public void SetUp()
        {
            _savedPersistent = UnityExtensions.CachedPersistentDataPath;
            _savedTemporary = UnityExtensions.CachedTemporaryCachePath;
            _root = Path.Combine(Path.GetTempPath(), "turbohttp-download-root", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(_root, "persistent"));
            Directory.CreateDirectory(Path.Combine(_root, "cache"));
        }

        [TearDown]
        public void TearDown()
        {
            UnityExtensions.CachedPersistentDataPath = _savedPersistent;
            UnityExtensions.CachedTemporaryCachePath = _savedTemporary;
            try
            {
                Directory.Delete(_root, true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }

        [Test]
        public void DownloadToPersistentDataAsync_FromThreadPool_UsesCachedRoot()
        {
            var persistentRoot = Path.Combine(_root, "persistent");
            UnityExtensions.CachedPersistentDataPath = persistentRoot;
            var payload = Encoding.UTF8.GetBytes("persistent");

            using var client = CreateClient(payload);
            var written = Task.Run(() => client.DownloadToPersistentDataAsync(
                    "https://example.test/a",
                    Path.Combine("sub", "a.bin")))
                .GetAwaiter().GetResult();

            Assert.AreEqual(Path.GetFullPath(Path.Combine(persistentRoot, "sub", "a.bin")), Path.GetFullPath(written));
            CollectionAssert.AreEqual(payload, File.ReadAllBytes(written));
        }

        [Test]
        public void DownloadToTempCacheAsync_FromThreadPool_UsesCachedRoot()
        {
            var cacheRoot = Path.Combine(_root, "cache");
            UnityExtensions.CachedTemporaryCachePath = cacheRoot;
            var payload = Encoding.UTF8.GetBytes("cache");

            using var client = CreateClient(payload);
            var written = Task.Run(() => client.DownloadToTempCacheAsync(
                    "https://example.test/b",
                    "b.bin",
                    new UnityAtomicWriteOptions()))
                .GetAwaiter().GetResult();

            Assert.AreEqual(Path.GetFullPath(Path.Combine(cacheRoot, "b.bin")), Path.GetFullPath(written));
            CollectionAssert.AreEqual(payload, File.ReadAllBytes(written));
        }

        [Test]
        public void Helpers_FromThreadPool_BeforeCache_FaultTaskWithInvalidOperation()
        {
            UnityExtensions.CachedPersistentDataPath = null;
            UnityExtensions.CachedTemporaryCachePath = null;

            using var client = CreateClient(new byte[] { 1 });
            var tasks = Task.Run(() => new[]
                {
                    client.DownloadToPersistentDataAsync("https://example.test/c", "c.bin"),
                    client.DownloadToTempCacheAsync("https://example.test/d", "d.bin")
                })
                .GetAwaiter().GetResult();

            for (var i = 0; i < tasks.Length; i++)
            {
                var task = tasks[i];
                var ex = AssertAsync.ThrowsAsync<InvalidOperationException>(() => task);
                StringAssert.Contains("main thread", ex.Message);
            }
        }

        private static UHttpClient CreateClient(byte[] payload)
        {
            return new UHttpClient(new UHttpClientOptions
            {
                Transport = new MockTransport(HttpStatusCode.OK, body: payload),
                DisposeTransport = true
            });
        }
    }
}
