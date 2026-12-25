#pragma warning disable CS0618 // exercises the obsolete TextureOptions members, which keep their behavior (#997)
using System;
using System.Collections;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;
using TurboHTTP.Unity;
using TurboHTTP.Unity.Decoders;
using UnityEngine;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// <see cref="Texture2DHandler"/> argument and limit handling: invalid options or pixelsPerUnit fail
    /// before any request is sent (#993); a MaxPixels violation after a managed decode is a limit
    /// failure, not a decoder failure that falls back to a second decode (#995).
    /// </summary>
    public class TextureHandlerValidationTests
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

        private static readonly Func<TextureOptions>[] InvalidOptions =
        {
            () => new TextureOptions { MaxConcurrentDecodes = 0 },
            () => new TextureOptions { MaxQueuedDecodes = 0 },
            () => new TextureOptions { MaxSourceBytes = 0 },
            () => new TextureOptions { MaxBodyBytes = -1 },
            () => new TextureOptions { MaxPixels = 0 },
            () => new TextureOptions { MaxPixels = -4 },
        };

        // #993
        [Test]
        public void GetTextureAsync_InvalidOptions_ThrowsBeforeAnyRequestIsSent(
            [NUnit.Framework.Range(0, 5)] int optionsCase)
        {
            var transport = new MockTransport(HttpStatusCode.OK);
            using var client = CreateClient(transport);
            var options = InvalidOptions[optionsCase]();

            AssertAsync.ThrowsAsync<ArgumentOutOfRangeException>(
                () => client.GetTextureAsync("https://example.test/image.png", options),
                Bound);

            Assert.AreEqual(0, transport.RequestCount, "no request is dispatched for invalid options");
        }

        // #993
        [Test]
        public void GetSpriteAsync_InvalidOptions_ThrowsBeforeAnyRequestIsSent(
            [NUnit.Framework.Range(0, 5)] int optionsCase)
        {
            var transport = new MockTransport(HttpStatusCode.OK);
            using var client = CreateClient(transport);
            var options = InvalidOptions[optionsCase]();

            AssertAsync.ThrowsAsync<ArgumentOutOfRangeException>(
                () => client.GetSpriteAsync("https://example.test/image.png", options),
                Bound);

            Assert.AreEqual(0, transport.RequestCount, "no request is dispatched for invalid options");
        }

        // #993
        [Test]
        public void GetSpriteAsync_InvalidPixelsPerUnit_ThrowsBeforeAnyRequestIsSent(
            [Values(0f, -1f, float.NaN)] float pixelsPerUnit)
        {
            var transport = new MockTransport(HttpStatusCode.OK);
            using var client = CreateClient(transport);

            var ex = AssertAsync.ThrowsAsync<ArgumentOutOfRangeException>(
                () => client.GetSpriteAsync(
                    "https://example.test/image.png",
                    pixelsPerUnit: pixelsPerUnit),
                Bound);

            Assert.AreEqual("pixelsPerUnit", ex.ParamName);
            Assert.AreEqual(0, transport.RequestCount, "no request is dispatched for an invalid pixelsPerUnit");
        }

        // #995: the payload is a valid 2x2 PNG, so a LoadImage fallback would succeed; the managed
        // decoder reports 4x4 against MaxPixels = 4. The call must fail with the limit error and never
        // fall back.
        [UnityTest]
        public IEnumerator ManagedDecode_DecodedImageOverMaxPixels_FailsWithoutLoadImageFallback()
        {
            // A LoadImage fallback would finish on the main thread, so the dispatcher must be there for a
            // regression to complete the task and fail the assertions below.
            _ = MainThreadDispatcher.Instance;
            yield return null;

            var png = CreatePngBytes(2, 2);
            var response = CreateResponse(png, "image/png");
            var decodeInput = Texture2DHandler.PrepareDecodeInput(
                response,
                new TextureOptions { MaxPixels = 4 });
            var decoder = new OversizedImageDecoder(width: 4, height: 4);

            var task = Texture2DHandler.DecodeAsync(
                decoder,
                "image/png",
                decodeInput,
                CancellationToken.None);

            // The managed decode runs on a thread-pool thread (#961, #1909).
            var deadline = Time.realtimeSinceStartup + (float)Bound.TotalSeconds;
            while (!task.IsCompleted && Time.realtimeSinceStartup < deadline)
                yield return null;

            try
            {
                Assert.IsTrue(task.IsCompleted, "the decode ended within " + Bound.TotalSeconds + " s");
                Assert.AreEqual(1, decoder.Calls, "the managed decoder ran");
                Assert.IsTrue(task.IsFaulted, "the limit violation fails the call; status was " + task.Status);
                var limit = task.Exception.GetBaseException();
                Assert.IsInstanceOf<TextureDecodeLimitException>(limit, task.Exception.ToString());
                Assert.IsInstanceOf<InvalidOperationException>(limit, "limit errors keep their former base type");
                StringAssert.Contains("MaxPixels", limit.Message);
                Assert.IsFalse(decodeInput.LastDecodeFellBackToUnity, "no LoadImage fallback ran");
            }
            finally
            {
                if (task.Status == TaskStatus.RanToCompletion && task.Result != null)
                    UnityEngine.Object.DestroyImmediate(task.Result);
            }
        }

        private static UHttpClient CreateClient(MockTransport transport)
        {
            return new UHttpClient(new UHttpClientOptions
            {
                Transport = transport,
                DisposeTransport = true
            });
        }

        private static UHttpResponse CreateResponse(byte[] body, string contentType)
        {
            var headers = new HttpHeaders();
            headers.Set("Content-Type", contentType);

            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/image.png"));
            return new UHttpResponse(HttpStatusCode.OK, headers, body, TimeSpan.Zero, request);
        }

        private static byte[] CreatePngBytes(int width, int height)
        {
            var texture = new Texture2D(width, height, TextureFormat.RGBA32, false);
            try
            {
                texture.Apply();
                return texture.EncodeToPNG();
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(texture);
            }
        }

        private sealed class OversizedImageDecoder : IImageDecoder
        {
            private readonly int _width;
            private readonly int _height;
            private int _calls;

            public OversizedImageDecoder(int width, int height)
            {
                _width = width;
                _height = height;
            }

            public int Calls => Volatile.Read(ref _calls);

            public string Id => "test-oversized";

            public bool CanDecode(string contentType, string fileExtension) => true;

            public Task<DecodedImage> DecodeAsync(
                ReadOnlyMemory<byte> encodedBytes,
                CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _calls);
                return Task.FromResult(new DecodedImage(_width, _height, new byte[_width * _height * 4]));
            }

            public Task WarmupAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        }
    }
}
