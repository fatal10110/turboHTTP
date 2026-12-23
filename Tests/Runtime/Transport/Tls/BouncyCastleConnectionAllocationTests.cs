#if NETCOREAPP
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// #909: what one new BouncyCastle connection allocates. The inner stream swallows the ClientHello and ends,
    /// so the reading is the client alone (streams, engine, key shares), without a server in the process.
    /// Compiled for .NET only, where <c>GC.GetTotalAllocatedBytes</c> is exact across threads.
    /// </summary>
    [TestFixture]
    public class BouncyCastleConnectionAllocationTests
    {
        private const int Connections = 20;
        private const int Rounds = 5;

        // Measured on .NET 8 (unit job, unoptimized shadow build), before #909 and after:
        //   this test alone in the process                                  62949 -> 25487
        //   in a run of the BouncyCastle, Saea, Tls, PoolLeak, Soak tests    60621 -> 23159
        // 37462 bytes (36.6 KiB) less either way. The budget is 36 KiB below the first "before" figure, so either
        // per-connection buffer coming back fails the test.
        private const long BytesBefore909 = 62949;
        private const long BudgetBytes = BytesBefore909 - 36 * 1024;

        [Test]
        public void NewConnection_DoesNotAllocateItsCiphertextBuffers()
        {
            var provider = BouncyCastleStreamHarness.GetProvider();
            AssertAsync.Run(async () =>
            {
                await ConnectAsync(provider, Connections); // warm: statics, JIT, pool

                var rounds = new AllocationRounds();
                for (int round = 0; round < Rounds; round++)
                {
                    long start = GC.GetTotalAllocatedBytes(precise: true);
                    await ConnectAsync(provider, Connections);
                    rounds.AddRound(GC.GetTotalAllocatedBytes(precise: true) - start, Connections);
                }

                TestContext.WriteLine($"[#909] bytes per new connection: {rounds.BytesPerUnit}, {rounds.Describe()}");
                Assert.LessOrEqual(rounds.BytesPerUnit, BudgetBytes, "bytes per new connection: " + rounds.Describe());
            });
        }

        private static async Task ConnectAsync(ITlsProvider provider, int count)
        {
            for (int i = 0; i < count; i++)
            {
                try
                {
                    await provider.WrapAsync(new EndedStream(), "localhost", Array.Empty<string>(), CancellationToken.None);
                    Assert.Fail("The handshake must fail: the peer sent nothing.");
                }
                catch (IOException)
                {
                    // The expected outcome of a connection closed before the ServerHello.
                }
            }
        }

        private sealed class EndedStream : Stream
        {
            public override bool CanRead => true;
            public override bool CanWrite => true;
            public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count) => 0;
            public override void Write(byte[] buffer, int offset, int count) { }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                Task.FromResult(0);

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                Task.CompletedTask;
        }
    }
}
#endif
