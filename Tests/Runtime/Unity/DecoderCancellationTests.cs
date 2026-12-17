using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Unity.Decoders;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// The managed PCM decoders report cancellation as a canceled task, never as a wrapped
    /// <see cref="InvalidOperationException"/> that the audio pipeline would log as a decode failure
    /// and answer with the Unity fallback, and they never throw synchronously (#962).
    /// </summary>
    public class DecoderCancellationTests
    {
        // Not a valid container: a decoder that parsed before honouring the token would fault.
        private static readonly byte[] Garbage = { 0x01, 0x02, 0x03, 0x04 };

        private static IAudioDecoder[] Decoders() => new IAudioDecoder[] { new WavPcmDecoder(), new AiffPcmDecoder() };

        [TestCaseSource(nameof(Decoders))]
        public void DecodeAsync_CanceledToken_ReturnsCanceledTaskWithoutThrowing(IAudioDecoder decoder)
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            Task<DecodedAudio> task = null;
            Assert.DoesNotThrow(() => task = decoder.DecodeAsync(Garbage, cts.Token),
                "DecodeAsync reports cancellation through its task, not synchronously");

            Assert.AreEqual(TaskStatus.Canceled, task.Status,
                "cancellation is not wrapped into a decode failure: " + task.Exception);
        }

        [TestCaseSource(nameof(Decoders))]
        public void DecodeAsync_MalformedPayload_ReturnsFaultedTaskWithoutThrowing(IAudioDecoder decoder)
        {
            Task<DecodedAudio> task = null;
            Assert.DoesNotThrow(() => task = decoder.DecodeAsync(Garbage, CancellationToken.None),
                "DecodeAsync reports a parse failure through its task, not synchronously");

            Assert.AreEqual(TaskStatus.Faulted, task.Status);
            Assert.IsInstanceOf<InvalidOperationException>(task.Exception.InnerException);
            Assert.IsInstanceOf<InvalidOperationException>(task.Exception.InnerException.InnerException,
                "the parse failure is kept as the inner exception");
        }
    }
}
