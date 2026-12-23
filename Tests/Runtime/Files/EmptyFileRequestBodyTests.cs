using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Files;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Files
{
    /// <summary>
    /// A file that was empty when its body was created and grew before the send fails the HTTP/1.1 send
    /// before the head; an unchanged empty file is sent as any empty body (#1769). HTTP/2:
    /// Http2ConnectionTests.EmptyFileBody.cs.
    /// </summary>
    [TestFixture]
    public class EmptyFileRequestBodyTests
    {
        private string _path;

        [SetUp]
        public void SetUp()
        {
            _path = Path.Combine(TestTempPath.Root, "empty-body-" + Guid.NewGuid().ToString("N") + ".log");
            File.WriteAllBytes(_path, Array.Empty<byte>());
        }

        [TearDown]
        public void TearDown() => File.Delete(_path);

        [TestCase(HttpMethod.POST)]
        [TestCase(HttpMethod.GET)]
        public void Send_EmptyFileThatGrew_FailsWithIOExceptionBeforeTheHead(HttpMethod method)
        {
            using var request = new UHttpRequest(method, new Uri("https://example.test/upload")).WithFileBody(_path);
            File.WriteAllBytes(_path, new byte[] { 1 });

            using var sink = new MemoryStream();
            var writeState = new Http11RequestWriteState();
            var error = AssertAsync.ThrowsAsync<Http11RequestException>(
                () => Http11RequestSerializer.SerializeAsync(request, sink, CancellationToken.None, writeState));

            Assert.IsInstanceOf<IOException>(error.InnerException);
            StringAssert.Contains("'" + Path.GetFileName(_path) + "'", error.InnerException.Message);
            StringAssert.DoesNotContain(TestTempPath.Root, error.InnerException.Message);
            Assert.AreEqual(0, sink.Length);
            Assert.IsTrue(writeState.BodySourceFailed);
        }

        [TestCase(HttpMethod.POST)]
        [TestCase(HttpMethod.PUT)]
        [TestCase(HttpMethod.GET)]
        public void Send_UnchangedEmptyFile_SendsTheBytesOfAnEmptyBody_EveryTime(HttpMethod method)
        {
            AssertAsync.Run(async () =>
            {
                using var withoutBody = new UHttpRequest(method, new Uri("https://example.test/upload"));
                using var request = new UHttpRequest(method, new Uri("https://example.test/upload")).WithFileBody(_path);

                var expected = await SerializeAsync(withoutBody);
                Assert.AreEqual(expected, await SerializeAsync(request));
                Assert.AreEqual(expected, await SerializeAsync(request));
                Assert.AreEqual(method != HttpMethod.GET, expected.Contains("\r\nContent-Length: 0\r\n"));
                StringAssert.EndsWith("\r\n\r\n", expected);

                // The check closed the file: an exclusive open succeeds.
                using var exclusive = new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            });
        }

        [Test]
        public void Send_EmptyFactoryBody_OpensNoSession()
        {
            AssertAsync.Run(async () =>
            {
                int opens = 0;
                using var request = new UHttpRequest(HttpMethod.POST, new Uri("https://example.test/upload"))
                    .WithBodyFactory(
                        _ =>
                        {
                            Interlocked.Increment(ref opens);
                            return new ValueTask<Stream>(new MemoryStream());
                        },
                        contentLength: 0);

                StringAssert.Contains("\r\nContent-Length: 0\r\n", await SerializeAsync(request));
                Assert.AreEqual(0, Volatile.Read(ref opens));
            });
        }

        private static async Task<string> SerializeAsync(UHttpRequest request)
        {
            using var sink = new MemoryStream();
            await Http11RequestSerializer.SerializeAsync(request, sink, CancellationToken.None).ConfigureAwait(false);
            return Encoding.ASCII.GetString(sink.ToArray());
        }
    }
}
