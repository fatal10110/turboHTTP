using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Transport.Http1;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>A pending head read ends the way a pending body read does (#120, #293, #656).</summary>
    [TestFixture]
    public sealed class HeadReadDisposeTests
    {
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

        [TestCase(true)]
        [TestCase(false)]
        public void Dispose_PendingHeadRead_FailsItAtOnce_AndTheLateEndDisposesTheStream(bool cancellable)
        {
            AssertAsync.Run(async () =>
            {
                // Its read ignores the token and the disposal, as on Mono and IL2CPP.
                var stream = new AbandonedReadStream();
                using var request = new CancellationTokenSource();
                var reader = new BufferedStreamReader(stream);
                var read = reader.EnsureBufferedAsync(cancellable ? request.Token : CancellationToken.None).AsTask();
                await stream.ReadPending.ConfigureAwait(false);

                reader.Dispose();

                Assert.IsInstanceOf<ObjectDisposedException>(await CaptureAsync(read).ConfigureAwait(false));
                Assert.IsFalse(stream.IsDisposed, "the read still runs");
                stream.EndRead(0);
                Assert.IsTrue(stream.IsDisposed, "a stream whose read was abandoned cannot be read in order");
            }, Guard);
        }

        [Test]
        public void SecondHeadRead_WhileOneIsPending_IsRefused_AndLeavesTheFirstAlone()
        {
            AssertAsync.Run(async () =>
            {
                var stream = new AbandonedReadStream();
                using var request = new CancellationTokenSource();
                using var reader = new BufferedStreamReader(stream);
                var first = reader.EnsureBufferedAsync(request.Token).AsTask();
                await stream.ReadPending.ConfigureAwait(false);

                var second = reader.EnsureBufferedAsync(request.Token).AsTask();

                Assert.IsInstanceOf<InvalidOperationException>(await CaptureAsync(second).ConfigureAwait(false));
                stream.EndRead("H");
                Assert.IsTrue(await first.ConfigureAwait(false));
                Assert.AreEqual(1, stream.ReadCount, "the refused read never reached the stream");
            }, Guard);
        }

        private static async Task<Exception> CaptureAsync(Task task)
        {
            try
            {
                await task.ConfigureAwait(false);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }
    }
}
