using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Unity.Decoders;
using UnityEngine;

namespace TurboHTTP.Tests.Decoders
{
    /// <summary>
    /// #1856: canceling the caller's token during a decoder's warmup cancels the warmup and is not logged as a
    /// decoder failure; every other exception of a decoder still is, and does not fail the warmup. The log handler
    /// here is managed, so the tests also run in the Unity-free harness.
    /// </summary>
    [TestFixture]
    public class DecoderWarmupCancellationTests
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

        private ILogHandler _originalHandler;
        private RecordingLogHandler _log;

        [SetUp]
        public void SetUp()
        {
            DecoderRegistry.ResetStaticState();
            _originalHandler = Debug.unityLogger.logHandler;
            _log = new RecordingLogHandler();
            Debug.unityLogger.logHandler = _log;
        }

        [TearDown]
        public void TearDown()
        {
            Debug.unityLogger.logHandler = _originalHandler;
            DecoderRegistry.ResetStaticState();
        }

        [Test]
        public void WarmupImageDecodersAsync_CanceledDuringTheLastDecoder_IsCanceledAndLogsNothing()
        {
            using var cts = new CancellationTokenSource();
            // The registry has no built-in image decoder, so this one is the last.
            DecoderRegistry.Initialize(builder => builder.AddImageDecoder(new StubDecoder("last", WaitForCancellation)));

            var warmup = DecoderRegistry.WarmupImageDecodersAsync(cts.Token);
            Assert.IsFalse(warmup.IsCompleted, "the decoder is warming up");
            cts.Cancel();

            AssertEnds(warmup, TaskStatus.Canceled);
            Assert.IsEmpty(_log.WarmupMessages());
        }

        [Test]
        public void WarmupAudioDecodersAsync_CanceledDuringADecoder_IsCanceledAndLogsNothing()
        {
            using var cts = new CancellationTokenSource();
            DecoderRegistry.Initialize(builder => builder.AddAudioDecoder(new StubDecoder("custom", WaitForCancellation)));

            var warmup = DecoderRegistry.WarmupAudioDecodersAsync(cts.Token);
            Assert.IsFalse(warmup.IsCompleted, "the decoder is warming up");
            cts.Cancel();

            AssertEnds(warmup, TaskStatus.Canceled);
            Assert.IsEmpty(_log.WarmupMessages());
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Warmup_CancellationOfTheDecodersOwn_IsLoggedAndTheNextDecoderIsWarmedUp(bool image)
        {
            using var own = new CancellationTokenSource();
            own.Cancel();
            using var caller = new CancellationTokenSource();
            var nextWarmedUp = false;

            var warmup = Warmup(
                image,
                caller.Token,
                new StubDecoder("failing", _ => Task.FromCanceled(own.Token)),
                new StubDecoder("next", _ =>
                {
                    nextWarmedUp = true;
                    return Task.CompletedTask;
                }));

            AssertEnds(warmup, TaskStatus.RanToCompletion);
            Assert.IsTrue(nextWarmedUp, "a decoder failure does not end the warmup");
            AssertFailureLoggedOnce("failing");
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Warmup_DecoderFails_IsLoggedAndTheNextDecoderIsWarmedUp(bool image)
        {
            var nextWarmedUp = false;

            var warmup = Warmup(
                image,
                CancellationToken.None,
                new StubDecoder("failing", _ => throw new InvalidOperationException("no codec")),
                new StubDecoder("next", _ =>
                {
                    nextWarmedUp = true;
                    return Task.CompletedTask;
                }));

            AssertEnds(warmup, TaskStatus.RanToCompletion);
            Assert.IsTrue(nextWarmedUp, "a decoder failure does not end the warmup");
            AssertFailureLoggedOnce("failing");
        }

        [Test]
        public void WarmupImageDecodersAsync_LastDecoderFailsAfterTheTokenIsCanceled_IsLogged()
        {
            using var cts = new CancellationTokenSource();

            var warmup = Warmup(true, cts.Token, new StubDecoder("failing", _ =>
            {
                cts.Cancel();
                throw new InvalidOperationException("no codec");
            }));

            AssertEnds(warmup, TaskStatus.RanToCompletion);
            AssertFailureLoggedOnce("failing");
        }

        private static Task Warmup(bool image, CancellationToken cancellationToken, params StubDecoder[] decoders)
        {
            DecoderRegistry.Initialize(builder =>
            {
                foreach (var decoder in decoders)
                {
                    if (image)
                        builder.AddImageDecoder(decoder);
                    else
                        builder.AddAudioDecoder(decoder);
                }
            });

            return image
                ? DecoderRegistry.WarmupImageDecodersAsync(cancellationToken)
                : DecoderRegistry.WarmupAudioDecodersAsync(cancellationToken);
        }

        private static async Task WaitForCancellation(CancellationToken cancellationToken)
        {
            var canceled = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(() => canceled.TrySetCanceled(cancellationToken)))
                await canceled.Task.ConfigureAwait(false);
        }

        private static void AssertEnds(Task warmup, TaskStatus expected)
        {
            Assert.IsTrue(SpinWait.SpinUntil(() => warmup.IsCompleted, Bound), "the warmup did not end");
            Assert.AreEqual(expected, warmup.Status, "warmup: " + warmup.Exception);
        }

        private void AssertFailureLoggedOnce(string id)
        {
            var messages = _log.WarmupMessages();
            Assert.AreEqual(1, messages.Count, string.Join("\n", messages));
            StringAssert.Contains("decoder warmup failed for '" + id + "'", messages[0]);
        }

        private sealed class StubDecoder : IImageDecoder, IAudioDecoder
        {
            private readonly Func<CancellationToken, Task> _warmup;

            internal StubDecoder(string id, Func<CancellationToken, Task> warmup)
            {
                Id = id;
                _warmup = warmup;
            }

            public string Id { get; }

            public bool CanDecode(string contentType, string fileExtension) => false;

            public Task WarmupAsync(CancellationToken cancellationToken = default) => _warmup(cancellationToken);

            Task<DecodedImage> IImageDecoder.DecodeAsync(
                ReadOnlyMemory<byte> encodedBytes,
                CancellationToken cancellationToken) =>
                Task.FromException<DecodedImage>(new NotSupportedException());

            Task<DecodedAudio> IAudioDecoder.DecodeAsync(
                ReadOnlyMemory<byte> encodedBytes,
                CancellationToken cancellationToken) =>
                Task.FromException<DecodedAudio>(new NotSupportedException());
        }

        // Keeps every message; other code may log at the same time, so the tests read only the warmup messages.
        private sealed class RecordingLogHandler : ILogHandler
        {
            private readonly List<string> _messages = new List<string>();

            internal List<string> WarmupMessages()
            {
                lock (_messages)
                    return _messages.FindAll(m => m.IndexOf("decoder warmup failed", StringComparison.Ordinal) >= 0);
            }

            public void LogFormat(LogType logType, UnityEngine.Object context, string format, params object[] args)
            {
                lock (_messages)
                    _messages.Add(string.Format(format, args));
            }

            public void LogException(Exception exception, UnityEngine.Object context)
            {
                lock (_messages)
                    _messages.Add(exception.ToString());
            }
        }
    }
}
