using System;
using System.IO;
using System.Text;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Middleware;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// Fixed-seed mutation tests for InflateLayerStream, one gzip or deflate content-coding layer (RFC 9110
    /// Section 8.4.1, RFC 1950-1952), the Unity mirror of the <c>inflate-layer</c> target in
    /// Tools~/fuzz/Targets.cs (#901). Input: [mode][body], mode bit 0 gzip, bit 1 the wire layer, bit 2
    /// async reads, bits 3-6 log2 of the read size. InvalidDataException and IOException are the documented
    /// failures; anything else, or more wire bytes charged than the body holds, is a defect.
    /// </summary>
    [TestFixture]
    public class InflateLayerFuzzRegressionTests
    {
        private const int Iterations = 1500;
        private const int MaxLength = 2048;

        [Test]
        public void InflateLayer_MutatedBodies_FailOnlyWithDocumentedExceptions()
        {
            var text = Encoding.ASCII.GetBytes("hello hello hello, compressed body " + new string('x', 200));
            var gzip = DecompressionZlibAndMultiMemberTests.GzipCompress(text);
            var zlib = DecompressionZlibAndMultiMemberTests.ZlibCompress(text);
            var raw = DecompressionZlibAndMultiMemberTests.RawDeflateCompress(text);
            var seeds = new[]
            {
                WithMode(1 | 2 | 4 | (12 << 3), gzip),
                WithMode(1, gzip),
                WithMode(1 | 2 | (6 << 3), Concat(gzip, gzip)),
                WithMode(1 | 2 | 4 | (8 << 3), Concat(gzip, new byte[] { 0, 0 })),
                WithMode(2 | 4 | (12 << 3), zlib),
                WithMode(1 << 3, zlib),
                WithMode(2 | 4 | (7 << 3), raw),
                WithMode(2 | (3 << 3), Concat(raw, new byte[] { 0xde, 0xad, 0xbe, 0xef })),
            };

            AssertAsync.Run(() => SeededMutator.RunAsync("inflate-layer", 901, Iterations, MaxLength, seeds, async data =>
            {
                if (data.Length == 0)
                    return;

                int mode = data[0];
                bool async = (mode & 4) != 0;
                var buffer = new byte[1 << ((mode >> 3) & 0x0F)];
                var budget = new DecompressionBudget(long.MaxValue, long.MaxValue, CancellationToken.None);
                var source = new MemoryStream(data, 1, data.Length - 1, writable: false);
                using (var layer = new InflateLayerStream(source, leaveOpen: false, gzip: (mode & 1) != 0, budget, sourceIsWire: (mode & 2) != 0))
                {
                    try
                    {
                        while (true)
                        {
                            int read = async
                                ? await layer.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None)
                                : layer.Read(buffer, 0, buffer.Length);
                            if (read == 0)
                                break;
                            Assert.IsTrue(read > 0 && read <= buffer.Length, "Read returned " + read);
                        }
                    }
                    catch (IOException ex)
                    {
                        // InvalidDataException derives from SystemException, not IOException: it has its own clause.
                        Assert.IsNotNull(ex.Message);
                    }
                    catch (InvalidDataException ex)
                    {
                        Assert.IsNotNull(ex.Message);
                    }
                }

                Assert.LessOrEqual(budget.WireBytes, data.Length - 1L, "wire bytes charged past the body");
            }));
        }

        private static byte[] WithMode(int mode, byte[] body) => Concat(new[] { (byte)mode }, body);

        private static byte[] Concat(byte[] first, byte[] second)
        {
            var result = new byte[first.Length + second.Length];
            Buffer.BlockCopy(first, 0, result, 0, first.Length);
            Buffer.BlockCopy(second, 0, result, first.Length, second.Length);
            return result;
        }
    }
}
