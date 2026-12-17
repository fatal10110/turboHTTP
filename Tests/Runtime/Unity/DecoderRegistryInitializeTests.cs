using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Unity.Decoders;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// <see cref="DecoderRegistry.Initialize"/> with a configure callback after the registry has
    /// bootstrapped throws instead of silently dropping the callback; a call without one stays a
    /// no-op (#959).
    /// </summary>
    public class DecoderRegistryInitializeTests
    {
        [SetUp]
        public void SetUp() => DecoderRegistry.ResetStaticState();

        [TearDown]
        public void TearDown() => DecoderRegistry.ResetStaticState();

        [Test]
        public void Initialize_WithConfigureAfterBootstrap_ThrowsAndDoesNotInvokeCallback()
        {
            DecoderRegistry.BootstrapDefaults();
            var invoked = false;

            var ex = Assert.Throws<InvalidOperationException>(
                () => DecoderRegistry.Initialize(builder =>
                {
                    invoked = true;
                    builder.AddImageDecoder(new NoopImageDecoder());
                }));

            StringAssert.Contains("already initialized", ex.Message);
            Assert.IsFalse(invoked, "a late callback is rejected, not run against a sealed registry");
        }

        [Test]
        public void Initialize_WithConfigureCalledTwice_SecondCallThrows()
        {
            var calls = 0;
            DecoderRegistry.Initialize(_ => calls++);

            Assert.Throws<InvalidOperationException>(() => DecoderRegistry.Initialize(_ => calls++));
            Assert.AreEqual(1, calls);
        }

        [Test]
        public void Initialize_WithoutConfigureAfterBootstrap_IsNoOp()
        {
            var calls = 0;
            DecoderRegistry.Initialize(_ => calls++);

            Assert.DoesNotThrow(() => DecoderRegistry.Initialize());
            Assert.DoesNotThrow(DecoderRegistry.BootstrapDefaults);
            Assert.AreEqual(1, calls);
        }

        [Test]
        public void Initialize_WithConfigureBeforeBootstrap_InvokesCallback()
        {
            var calls = 0;

            DecoderRegistry.Initialize(_ => calls++);

            Assert.AreEqual(1, calls);
        }

        private sealed class NoopImageDecoder : IImageDecoder
        {
            public string Id => "test-noop";

            public bool CanDecode(string contentType, string fileExtension) => false;

            public Task<DecodedImage> DecodeAsync(ReadOnlyMemory<byte> encodedBytes, CancellationToken cancellationToken) =>
                Task.FromException<DecodedImage>(new NotSupportedException());

            public Task WarmupAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        }
    }
}
