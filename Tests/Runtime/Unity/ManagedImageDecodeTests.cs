using System;
using System.Collections;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Unity;
using TurboHTTP.Unity.Decoders;
using UnityEngine;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// A successful managed image decode builds the texture from the decoder's RGBA32 base level,
    /// with or without a mip chain, instead of failing and falling back to <c>Texture2D.LoadImage</c>
    /// with a warning (#996).
    /// </summary>
    public class ManagedImageDecodeTests
    {
        private const float WaitBoundSeconds = 30f;

        // Not an image: a fallback to LoadImage cannot produce the decoder's pixels.
        private static readonly byte[] EncodedBytes = { 0x01, 0x02, 0x03, 0x04 };

        [UnityTest]
        public IEnumerator DecodeAsync_ManagedDecoderWithMipMaps_UsesDecodedPixelsWithoutFallback()
        {
            return AssertManagedDecode(mipMaps: true);
        }

        [UnityTest]
        public IEnumerator DecodeAsync_ManagedDecoderWithoutMipMaps_UsesDecodedPixelsWithoutFallback()
        {
            return AssertManagedDecode(mipMaps: false);
        }

        private static IEnumerator AssertManagedDecode(bool mipMaps)
        {
            using var logged = new ErrorLogRecorder(includeWarnings: true);
            _ = MainThreadDispatcher.Instance;
            yield return null;

            var pixels = new byte[]
            {
                255, 0, 0, 255, 0, 255, 0, 255,
                0, 0, 255, 255, 255, 255, 255, 128
            };
            var decoder = new FixedImageDecoder(2, 2, pixels);
            var decodeInput = new Texture2DHandler.DecodeInput(
                EncodedBytes,
                new TextureOptions { MipMaps = mipMaps, Readable = true });

            var task = Texture2DHandler.DecodeAsync(decoder, "image/x-test", decodeInput, CancellationToken.None);
            var deadline = Time.realtimeSinceStartup + WaitBoundSeconds;
            while (!task.IsCompleted && Time.realtimeSinceStartup < deadline)
                yield return null;

            Texture2D texture = null;
            try
            {
                Assert.AreEqual(TaskStatus.RanToCompletion, task.Status, "decode: " + task.Exception);
                texture = task.Result;
                Assert.AreEqual(1, decoder.Calls);
                Assert.IsTrue(decodeInput.LastDecodeUsedThreaded, "the managed decode produced the texture");
                Assert.IsFalse(decodeInput.LastDecodeFellBackToUnity, "no fallback to Texture2D.LoadImage");
                Assert.AreEqual(2, texture.width);
                Assert.AreEqual(2, texture.height);
                Assert.AreEqual(mipMaps ? 2 : 1, texture.mipmapCount, "Apply generates the mip chain");

                var actual = texture.GetPixels32(0);
                Assert.AreEqual(4, actual.Length);
                for (var i = 0; i < actual.Length; i++)
                {
                    Assert.AreEqual(pixels[i * 4], actual[i].r, "r of pixel " + i);
                    Assert.AreEqual(pixels[i * 4 + 1], actual[i].g, "g of pixel " + i);
                    Assert.AreEqual(pixels[i * 4 + 2], actual[i].b, "b of pixel " + i);
                    Assert.AreEqual(pixels[i * 4 + 3], actual[i].a, "a of pixel " + i);
                }

                logged.AssertNone("a successful managed decode logs no warning or error");
            }
            finally
            {
                if (texture != null)
                    UnityEngine.Object.Destroy(texture);
            }
        }

        private sealed class FixedImageDecoder : IImageDecoder
        {
            private readonly int _width;
            private readonly int _height;
            private readonly byte[] _rgba32;
            private int _calls;

            public FixedImageDecoder(int width, int height, byte[] rgba32)
            {
                _width = width;
                _height = height;
                _rgba32 = rgba32;
            }

            public int Calls => Volatile.Read(ref _calls);

            public string Id => "test-fixed";

            public bool CanDecode(string contentType, string fileExtension) => true;

            public Task<DecodedImage> DecodeAsync(ReadOnlyMemory<byte> encodedBytes, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _calls);
                return Task.FromResult(new DecodedImage(_width, _height, (byte[])_rgba32.Clone()));
            }

            public Task WarmupAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        }
    }
}
